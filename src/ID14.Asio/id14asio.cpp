// iD14 Open Driver - ASIO driver.
//
// An in-process COM object implementing the ASIO driver interface. The card itself is owned by the
// iD14 Open Driver service (WinUSB, user mode); this DLL exchanges audio with the service through
// shared memory (link.h). Input arrives from the card every millisecond and wakes the driver thread,
// which performs one bufferSwitch per buffer of input and hands the host's output back to the
// service, which plays it on the mixer's DAW 1-4 inputs. Everything runs on the card's clock.
//
// The ASIO interface below is declared from its public binary description (vtable order, structs,
// constants); no Steinberg SDK code is used. "ASIO" is a trademark of Steinberg Media Technologies.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <objbase.h>
#include <olectl.h>
#include <shellapi.h>
#include <avrt.h>
#include <mmsystem.h>
#include <stdio.h>
#include <string.h>
#include <new>
#include "link.h"

#pragma comment(lib, "avrt.lib")
#pragma comment(lib, "winmm.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "user32.lib")

#include "asio_abi.h"

// ---------------------------------------------------------------------------- driver identity
// {6E3C1F7A-2B94-4D51-9A0E-7C1D2F8B4A63}
static const CLSID CLSID_ID14Asio = { 0x6e3c1f7a, 0x2b94, 0x4d51, { 0x9a, 0x0e, 0x7c, 0x1d, 0x2f, 0x8b, 0x4a, 0x63 } };
static const wchar_t* kClsidStr = L"{6E3C1F7A-2B94-4D51-9A0E-7C1D2F8B4A63}";
static const wchar_t* kAsioKey = L"SOFTWARE\\ASIO\\iD14 Open Driver";
static const char* kDriverName = "iD14 Open Driver";
static const long kDriverVersion = 1;

static HINSTANCE g_module;
static volatile LONG g_objects, g_locks;

static const int kMinBuffer = 32, kMaxBuffer = 2048, kPreferredBuffer = 256;
static const int kRates[] = { 44100, 48000, 88200, 96000 };
static const char* kInNames[] = { "Mic 1", "Mic 2", "Optical 1", "Optical 2", "Optical 3", "Optical 4",
                                  "Optical 5", "Optical 6", "Optical 7", "Optical 8" };
static const char* kOutNames[] = { "DAW 1", "DAW 2", "DAW 3", "DAW 4" };
enum { kInCh = 10, kOutCh = 4 };

static inline int64_t Load64(volatile int64_t* p) { return InterlockedCompareExchange64((volatile LONG64*)p, 0, 0); }
static inline void Store64(volatile int64_t* p, int64_t v) { InterlockedExchange64((volatile LONG64*)p, v); }
static bool RateOk(double r) { for (int k : kRates) if ((int)r == k && r == (double)k) return true; return false; }

static bool ProcessAlive(DWORD pid)
{
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!h) return GetLastError() == ERROR_ACCESS_DENIED;
    DWORD code = 0;
    bool alive = GetExitCodeProcess(h, &code) && code == STILL_ACTIVE;
    CloseHandle(h);
    return alive;
}

// ---------------------------------------------------------------------------- the driver
class ID14Asio;
static ID14Asio* volatile g_owner;   // the one instance in this process that holds the device

class ID14Asio : public IASIO
{
    LONG _refs = 1;
    char _error[128] = "";

    HANDLE _map = nullptr, _tick = nullptr;
    LinkHeader* _hdr = nullptr;
    float* _inRing = nullptr;
    float* _outRing = nullptr;
    int64_t _mask = 0;
    bool _ready = false;           // init() succeeded and the device is claimed

    // buffers
    long _bufSize = 0;
    ASIOCallbacks* _cb = nullptr;
    int32_t* _inBuf[kInCh][2] = {};
    int32_t* _outBuf[kOutCh][2] = {};
    bool _buffers = false;

    // streaming
    HANDLE _thread = nullptr;
    DWORD _threadId = 0;
    volatile LONG _running = 0;
    int _rate = 48000;             // the rate the host was last told about
    int64_t _inRead = 0, _outPos = 0;
    long _pendingOut = -1;         // output half filled in the previous cycle, copied at the next boundary
    volatile LONG64 _samplePos = 0, _stampNs = 0;
    bool _resetAsked = false;

public:
    ID14Asio() { InterlockedIncrement(&g_objects); }
    virtual ~ID14Asio()
    {
        stop();
        disposeBuffers();
        Close();
        InterlockedDecrement(&g_objects);
    }

    // IUnknown. Hosts ask for the driver's CLSID as the interface id.
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == CLSID_ID14Asio) { *ppv = static_cast<IASIO*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&_refs);
        if (r == 0) delete this;
        return r;
    }

    void Fail(const char* msg) { strncpy_s(_error, msg, _TRUNCATE); }

    // Lets go of the device and the shared memory (also after a failed init).
    void Close()
    {
        if (_ready && _hdr)
        {
            _hdr->clientActive = 0;
            InterlockedCompareExchange((volatile LONG*)&_hdr->clientPid, 0, (LONG)GetCurrentProcessId());
        }
        if (_ready) InterlockedCompareExchangePointer((void* volatile*)&g_owner, nullptr, this);
        _ready = false;
        if (_hdr) { UnmapViewOfFile(_hdr); _hdr = nullptr; }
        if (_map) { CloseHandle(_map); _map = nullptr; }
        if (_tick) { CloseHandle(_tick); _tick = nullptr; }
        _inRing = _outRing = nullptr;
    }

    ASIOBool InitFailed(const char* msg) { Fail(msg); Close(); return ASIOFalse; }

    ASIOBool init(void*) override
    {
        if (_ready) return ASIOTrue;
        Close();
        _map = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, ID14_LINK_MAPPING);
        if (!_map) return InitFailed("The iD14 Open Driver service is not running.");
        _tick = OpenEventW(SYNCHRONIZE, FALSE, ID14_LINK_TICK);
        _hdr = (LinkHeader*)MapViewOfFile(_map, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, 0);
        if (!_hdr || !_tick) return InitFailed("Cannot connect to the iD14 Open Driver service.");
        if (_hdr->magic != ID14_LINK_MAGIC || _hdr->version != ID14_LINK_VERSION
            || _hdr->inChannels != kInCh || _hdr->outChannels != kOutCh || _hdr->ringFrames <= 0
            || (_hdr->ringFrames & (_hdr->ringFrames - 1)))
            return InitFailed("The iD14 Open Driver service is a different version; reinstall it.");
        _mask = _hdr->ringFrames - 1;
        _inRing = (float*)((char*)_hdr + ID14_LINK_HEADER);
        _outRing = _inRing + (size_t)_hdr->ringFrames * kInCh;

        // one instance per process, one process at a time; take over from a host that died
        if (InterlockedCompareExchangePointer((void* volatile*)&g_owner, this, nullptr) != nullptr)
            return InitFailed("The iD14 is already open in this program.");
        LONG me = (LONG)GetCurrentProcessId();
        bool claimed = false;
        for (int tries = 0; tries < 3 && !claimed; tries++)
        {
            LONG cur = InterlockedCompareExchange((volatile LONG*)&_hdr->clientPid, me, 0);
            if (cur == 0 || cur == me) { claimed = true; break; }
            if (ProcessAlive((DWORD)cur)) break;
            if (InterlockedCompareExchange((volatile LONG*)&_hdr->clientPid, 0, cur) == cur) _hdr->clientActive = 0;
        }
        if (!claimed)
        {
            InterlockedCompareExchangePointer((void* volatile*)&g_owner, nullptr, this);
            return InitFailed("The iD14 is in use by another ASIO program.");
        }
        _ready = true;
        if (_hdr->sampleRate > 0) _rate = _hdr->sampleRate;
        return ASIOTrue;
    }

    void getDriverName(char* name) override { strcpy_s(name, 32, kDriverName); }
    long getDriverVersion() override { return kDriverVersion; }
    void getErrorMessage(char* s) override { strcpy_s(s, 124, _error); }

    ASIOError getChannels(long* in, long* out) override
    {
        if (!_ready) return ASE_NotPresent;
        if (in) *in = kInCh;
        if (out) *out = kOutCh;
        return ASE_OK;
    }

    // Silence kept ahead of the service's playback: input comes in 1 ms bursts and playback takes
    // 104 frames at a time (UsbPlayback.FramesPerTransfer), so one buffer plus one such block plus
    // 4 ms of slack never runs dry.
    long Slack() const { return 104 + 4 * _rate / 1000; }
    long Prefill() const { return _bufSize + Slack(); }

    ASIOError getLatencies(long* in, long* out) override
    {
        if (!_ready) return ASE_NotPresent;
        long b = _bufSize ? _bufSize : kPreferredBuffer;
        long play = _hdr->playLatency > 0 ? _hdr->playLatency : 16 * _rate / 1000;
        if (in) *in = b + _rate / 1000;                    // plus one USB transfer of input
        // output is taken at the next buffer boundary (one buffer), then waits behind the cushion and the USB transfers
        if (out) *out = b + b + Slack() + play;
        return ASE_OK;
    }

    ASIOError getBufferSize(long* mn, long* mx, long* pref, long* gran) override
    {
        if (!_ready) return ASE_NotPresent;
        if (mn) *mn = kMinBuffer;
        if (mx) *mx = kMaxBuffer;
        if (pref) *pref = kPreferredBuffer;
        if (gran) *gran = -1;   // powers of two
        return ASE_OK;
    }

    ASIOError canSampleRate(ASIOSampleRate r) override
    {
        if (!_ready) return ASE_NotPresent;
        return RateOk(r) ? ASE_OK : ASE_NoClock;
    }

    ASIOError getSampleRate(ASIOSampleRate* r) override
    {
        if (!_ready) return ASE_NotPresent;
        if (!r) return ASE_InvalidParameter;
        if (_hdr->sampleRate > 0 && !_running) _rate = _hdr->sampleRate;   // reported now, so adopted
        *r = _rate;
        return ASE_OK;
    }

    ASIOError setSampleRate(ASIOSampleRate r) override
    {
        if (!_ready) return ASE_NotPresent;
        if (r == 0) return ASE_OK;   // "external sync": the card keeps its own clock
        if (!RateOk(r)) return ASE_NoClock;
        int want = (int)r;
        if (_hdr->sampleRate == want) { _rate = want; _resetAsked = false; return ASE_OK; }
        if (_running) return ASE_InvalidMode;                 // change it while stopped
        if (_hdr->sampleRate <= 0) { Fail("The iD14 is not streaming (unplugged or starting)."); return ASE_NoClock; }
        _hdr->requestedRate = want;
        for (int i = 0; i < 120; i++)   // the card re-clocks and the stream restarts: up to 6 s
        {
            Sleep(50);
            if (_hdr->sampleRate == want) { _rate = want; _resetAsked = false; return ASE_OK; }
        }
        Fail("The iD14 did not switch to the requested sample rate.");
        return ASE_HWMalfunction;
    }

    ASIOError getClockSources(ASIOClockSource* clocks, long* num) override
    {
        if (!clocks || !num || *num < 1) return ASE_InvalidParameter;
        memset(clocks, 0, sizeof(*clocks));
        clocks->index = 0; clocks->associatedChannel = -1; clocks->associatedGroup = -1; clocks->isCurrentSource = ASIOTrue;
        strcpy_s(clocks->name, "iD14 (set in the iD14 mixer)");
        *num = 1;
        return ASE_OK;
    }

    ASIOError setClockSource(long ref) override { return ref == 0 ? ASE_OK : ASE_InvalidParameter; }

    ASIOError getSamplePosition(ASIOSamples* pos, ASIOTimeStamp* ts) override
    {
        if (!_running) return ASE_SPNotAdvancing;
        uint64_t p = (uint64_t)InterlockedCompareExchange64(&_samplePos, 0, 0);
        uint64_t t = (uint64_t)InterlockedCompareExchange64(&_stampNs, 0, 0);
        if (pos) { pos->hi = (unsigned long)(p >> 32); pos->lo = (unsigned long)p; }
        if (ts) { ts->hi = (unsigned long)(t >> 32); ts->lo = (unsigned long)t; }
        return ASE_OK;
    }

    ASIOError getChannelInfo(ASIOChannelInfo* info) override
    {
        if (!_ready) return ASE_NotPresent;
        if (!info) return ASE_InvalidParameter;
        long n = info->isInput ? kInCh : kOutCh;
        if (info->channel < 0 || info->channel >= n) return ASE_InvalidParameter;
        info->isActive = info->isInput ? (_inBuf[info->channel][0] != nullptr) : (_outBuf[info->channel][0] != nullptr);
        info->channelGroup = 0;
        info->type = ASIOSTInt32LSB;
        strcpy_s(info->name, info->isInput ? kInNames[info->channel] : kOutNames[info->channel]);
        return ASE_OK;
    }

    ASIOError createBuffers(ASIOBufferInfo* infos, long num, long size, ASIOCallbacks* cb) override
    {
        if (!_ready) return ASE_NotPresent;
        if (_running) return ASE_InvalidMode;
        if (!infos || !cb || !cb->bufferSwitch || num <= 0 || size < kMinBuffer || size > kMaxBuffer) return ASE_InvalidParameter;
        disposeBuffers();
        for (long i = 0; i < num; i++)
        {
            long ch = infos[i].channelNum;
            bool in = infos[i].isInput != ASIOFalse;
            if (ch < 0 || ch >= (in ? kInCh : kOutCh)) { disposeBuffers(); return ASE_InvalidParameter; }
            int32_t** slot = in ? _inBuf[ch] : _outBuf[ch];
            if (slot[0]) { disposeBuffers(); return ASE_InvalidParameter; }   // listed twice
            for (int b = 0; b < 2; b++)
            {
                slot[b] = (int32_t*)_aligned_malloc(sizeof(int32_t) * size, 64);
                if (!slot[b]) { disposeBuffers(); return ASE_NoMemory; }
                memset(slot[b], 0, sizeof(int32_t) * size);
                infos[i].buffers[b] = slot[b];
            }
        }
        _bufSize = size;
        _cb = cb;
        _buffers = true;
        return ASE_OK;
    }

    ASIOError disposeBuffers() override
    {
        if (OnAudioThread()) return ASE_InvalidMode;   // cannot free what the running callback uses
        stop();
        for (auto& c : _inBuf) for (auto& b : c) { _aligned_free(b); b = nullptr; }
        for (auto& c : _outBuf) for (auto& b : c) { _aligned_free(b); b = nullptr; }
        _buffers = false;
        _cb = nullptr;
        return ASE_OK;
    }

    ASIOError start() override
    {
        if (!_ready || !_buffers) return ASE_InvalidMode;
        if (_running) return ASE_OK;
        Join();                                        // a thread that a callback told to stop
        _resetAsked = false;
        _pendingOut = -1;
        InterlockedExchange64(&_samplePos, 0);
        Resync();
        _hdr->clientActive = 1;
        InterlockedExchange(&_running, 1);
        _thread = CreateThread(nullptr, 0, ThreadProc, this, 0, &_threadId);
        if (!_thread)
        {
            InterlockedExchange(&_running, 0);
            _hdr->clientActive = 0;
            Fail("Cannot start the audio thread.");
            return ASE_HWMalfunction;
        }
        return ASE_OK;
    }

    ASIOError stop() override
    {
        InterlockedExchange(&_running, 0);
        if (_hdr) _hdr->clientActive = 0;
        if (OnAudioThread()) return ASE_OK;            // called from a callback: the thread ends by itself
        Join();
        return ASE_OK;
    }

    ASIOError controlPanel() override
    {
        // open the iD14 mixer from the install folder recorded by setup
        wchar_t dir[MAX_PATH] = L""; DWORD len = sizeof(dir);
        if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\ID14OpenDriver",
                         L"InstallLocation", RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, dir, &len) != ERROR_SUCCESS)
            return ASE_NotPresent;
        wchar_t exe[MAX_PATH];
        swprintf_s(exe, L"%s\\iD14.exe", dir);
        return (INT_PTR)ShellExecuteW(nullptr, L"open", exe, nullptr, dir, SW_SHOWNORMAL) > 32 ? ASE_OK : ASE_NotPresent;
    }

    ASIOError future(long, void*) override { return ASE_NotPresent; }
    ASIOError outputReady() override { return ASE_NotPresent; }

private:
    bool OnAudioThread() const { return _thread && GetCurrentThreadId() == _threadId; }

    // Waits for the audio thread to end. Never times out: freeing buffers under a running callback
    // would crash the host.
    void Join()
    {
        if (!_thread || OnAudioThread()) return;
        WaitForSingleObject(_thread, INFINITE);
        CloseHandle(_thread);
        _thread = nullptr;
        _threadId = 0;
    }

    // Start reading at the newest input and put a cushion of silence ahead of the service's playback.
    void Resync()
    {
        _inRead = Load64(&_hdr->inWritten);
        Reprime();
    }

    void Reprime()
    {
        int64_t r = Load64(&_hdr->outRead);
        int64_t w = r + Prefill();
        for (int64_t f = r; f < w; f++)
            for (int c = 0; c < kOutCh; c++) _outRing[(f & _mask) * kOutCh + c] = 0.f;
        _outPos = w;
        Store64(&_hdr->outWritten, _outPos);
    }

    bool HostSupports(long selector)
    {
        return _cb && _cb->asioMessage && _cb->asioMessage(kAsioSelectorSupported, selector, nullptr, nullptr) == 1;
    }

    // Hands output half `half` (filled by the host during the previous cycle) to the service.
    void CommitOutput(long half)
    {
        // the service ran ahead of us (we stalled): start again behind a fresh cushion
        if (_outPos - Load64(&_hdr->outRead) < _bufSize) Reprime();
        const long n = _bufSize;
        for (long f = 0; f < n; f++)
        {
            float* dst = _outRing + ((_outPos + f) & _mask) * kOutCh;
            for (int c = 0; c < kOutCh; c++)
                dst[c] = _outBuf[c][half] ? (float)(_outBuf[c][half][f] / 2147483648.0) : 0.f;
        }
        _outPos += n;
        Store64(&_hdr->outWritten, _outPos);
    }

    void Process(long idx)
    {
        const long n = _bufSize;
        for (int c = 0; c < kInCh; c++)
        {
            int32_t* dst = _inBuf[c][idx];
            if (!dst) continue;
            for (long f = 0; f < n; f++)
            {
                double x = _inRing[((_inRead + f) & _mask) * kInCh + c] * 2147483648.0;
                dst[f] = x >= 2147483647.0 ? 2147483647 : x <= -2147483648.0 ? (int32_t)0x80000000 : (int32_t)x;
            }
        }
        _inRead += n;
        // the other half was filled during the previous cycle; the host may still be filling `idx`
        // after bufferSwitch returns (outputReady is not offered), so it is taken next time
        if (_pendingOut >= 0) CommitOutput(_pendingOut);
        InterlockedExchange64(&_stampNs, (LONG64)timeGetTime() * 1000000);
        _cb->bufferSwitch(idx, ASIOTrue);
        InterlockedExchangeAdd64(&_samplePos, n);
        _pendingOut = idx;
    }

    static DWORD WINAPI ThreadProc(void* p) { static_cast<ID14Asio*>(p)->Run(); return 0; }

    void Run()
    {
        InterlockedIncrement(&g_objects);              // keep the DLL loaded while this thread runs
        DWORD task = 0;
        HANDLE mm = AvSetMmThreadCharacteristicsW(L"Pro Audio", &task);
        if (mm) AvSetMmThreadPriority(mm, AVRT_PRIORITY_CRITICAL);
        else SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
        timeBeginPeriod(1);
        int gen = _hdr->generation;
        long idx = 0;
        while (_running)
        {
            WaitForSingleObject(_tick, 50);
            if (!_running) break;
            _hdr->clientActive = 1;                    // re-assert (a service restart or cleanup may clear it)
            int rate = _hdr->sampleRate;
            if (rate <= 0) continue;                   // the card is re-clocking or gone
            if (rate != _rate)
            {
                // changed outside the host (iD14 mixer)
                if (HostSupports(kAsioResetRequest))
                {
                    if (!_resetAsked) { _resetAsked = true; _cb->asioMessage(kAsioResetRequest, 0, nullptr, nullptr); }
                    continue;                          // wait for the host to stop and start again
                }
                if (_cb->sampleRateDidChange) _cb->sampleRateDidChange(rate);
                _rate = rate;
                gen = _hdr->generation;
                Resync();
                _pendingOut = -1;
                continue;
            }
            int64_t w = Load64(&_hdr->inWritten);
            if (_hdr->generation != gen || w < _inRead || w - _inRead > (_mask + 1) - _bufSize)
            {
                // stream restarted, service restarted, or we fell a whole ring behind
                gen = _hdr->generation;
                Resync();
                _pendingOut = -1;
                continue;
            }
            while (_running && w - _inRead >= _bufSize)
            {
                Process(idx);
                idx ^= 1;
            }
        }
        timeEndPeriod(1);
        if (mm) AvRevertMmThreadCharacteristics(mm);
        InterlockedDecrement(&g_objects);
    }
};

// ---------------------------------------------------------------------------- COM plumbing
class Factory : public IClassFactory
{
public:
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) { *ppv = this; return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return 2; }
    STDMETHODIMP_(ULONG) Release() override { return 1; }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        ID14Asio* d = new (std::nothrow) ID14Asio();
        if (!d) return E_OUTOFMEMORY;
        HRESULT hr = d->QueryInterface(riid, ppv);
        d->Release();
        return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override
    {
        if (lock) InterlockedIncrement(&g_locks); else InterlockedDecrement(&g_locks);
        return S_OK;
    }
};
static Factory g_factory;

extern "C" BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, void*)
{
    if (reason == DLL_PROCESS_ATTACH) { g_module = h; DisableThreadLibraryCalls(h); }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    if (clsid != CLSID_ID14Asio) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

STDAPI DllCanUnloadNow() { return (g_objects == 0 && g_locks == 0) ? S_OK : S_FALSE; }

static LONG SetString(HKEY root, const wchar_t* key, const wchar_t* name, const wchar_t* value)
{
    HKEY k;
    LONG r = RegCreateKeyExW(root, key, 0, nullptr, 0, KEY_WRITE, nullptr, &k, nullptr);
    if (r != ERROR_SUCCESS) return r;
    r = RegSetValueExW(k, name, 0, REG_SZ, (const BYTE*)value, (DWORD)((wcslen(value) + 1) * sizeof(wchar_t)));
    RegCloseKey(k);
    return r;
}

STDAPI DllRegisterServer()
{
    wchar_t path[MAX_PATH];
    if (!GetModuleFileNameW(g_module, path, MAX_PATH)) return SELFREG_E_CLASS;
    wchar_t key[128], inproc[160];
    swprintf_s(key, L"SOFTWARE\\Classes\\CLSID\\%s", kClsidStr);
    swprintf_s(inproc, L"%s\\InprocServer32", key);
    if (SetString(HKEY_LOCAL_MACHINE, key, nullptr, L"iD14 Open Driver ASIO") != ERROR_SUCCESS
        || SetString(HKEY_LOCAL_MACHINE, inproc, nullptr, path) != ERROR_SUCCESS
        || SetString(HKEY_LOCAL_MACHINE, inproc, L"ThreadingModel", L"Apartment") != ERROR_SUCCESS
        || SetString(HKEY_LOCAL_MACHINE, kAsioKey, L"CLSID", kClsidStr) != ERROR_SUCCESS
        || SetString(HKEY_LOCAL_MACHINE, kAsioKey, L"Description", L"iD14 Open Driver") != ERROR_SUCCESS)
        return SELFREG_E_CLASS;
    return S_OK;
}

STDAPI DllUnregisterServer()
{
    wchar_t key[128];
    swprintf_s(key, L"SOFTWARE\\Classes\\CLSID\\%s", kClsidStr);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, key);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, kAsioKey);
    return S_OK;
}
