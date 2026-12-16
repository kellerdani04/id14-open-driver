// Minimal ASIO host for testing the iD14 Open Driver ASIO driver.
//   asiotest [seconds] [bufferSize] [rate]
// Loads the driver like a DAW does, records all inputs (prints peaks per input), plays a 440 Hz tone
// at -20 dBFS on outputs 1/2 (DAW 1/2), and checks that buffer switches arrive at the sample rate.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <objbase.h>
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <stdint.h>
#include "../../src/ID14.Asio/asio_abi.h"
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "advapi32.lib")

static IASIO* g_drv;
static ASIOBufferInfo g_bufs[14];
static long g_size, g_switches, g_resets;
static double g_rate, g_phase;
static float g_peak[10];

static void bufferSwitch(long idx, ASIOBool)
{
    for (int c = 0; c < 10; c++)
    {
        const int32_t* in = (const int32_t*)g_bufs[c].buffers[idx];
        for (long f = 0; f < g_size; f++) { float a = fabsf(in[f] / 2147483648.f); if (a > g_peak[c]) g_peak[c] = a; }
    }
    for (int c = 0; c < 4; c++)
    {
        int32_t* out = (int32_t*)g_bufs[10 + c].buffers[idx];
        double ph = g_phase;
        for (long f = 0; f < g_size; f++)
        {
            out[f] = c < 2 ? (int32_t)(sin(ph) * 0.1 * 2147483647.0) : 0;
            ph += 2 * 3.14159265358979 * 440 / g_rate;
        }
        if (c == 3) g_phase = fmod(ph, 2 * 3.14159265358979);
    }
    InterlockedIncrement(&g_switches);
}
static void sampleRateDidChange(ASIOSampleRate r) { printf("sampleRateDidChange %.0f\n", r); }
static long asioMessage(long sel, long value, void*, double*)
{
    if (sel == kAsioSelectorSupported) return value == kAsioResetRequest || value == kAsioEngineVersion ? 1 : 0;
    if (sel == kAsioEngineVersion) return 2;
    if (sel == kAsioResetRequest) { InterlockedIncrement(&g_resets); return 1; }
    return 0;
}
static ASIOTime* bufferSwitchTimeInfo(ASIOTime* t, long idx, ASIOBool d) { bufferSwitch(idx, d); return t; }

int main(int argc, char** argv)
{
    int seconds = argc > 1 ? atoi(argv[1]) : 5;
    long want = argc > 2 ? atol(argv[2]) : 0;
    double rate = argc > 3 ? atof(argv[3]) : 0;
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    wchar_t clsidStr[64]; DWORD len = sizeof(clsidStr);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\ASIO\\iD14 Open Driver", L"CLSID", RRF_RT_REG_SZ, nullptr, clsidStr, &len))
    { printf("FAIL: driver not registered under HKLM\\SOFTWARE\\ASIO\n"); return 1; }
    CLSID clsid; CLSIDFromString(clsidStr, &clsid);
    HRESULT hr = CoCreateInstance(clsid, nullptr, CLSCTX_INPROC_SERVER, clsid, (void**)&g_drv);
    if (FAILED(hr)) { printf("FAIL: CoCreateInstance 0x%08lx\n", hr); return 1; }
    char name[32] = "", err[124] = "";
    if (!g_drv->init(GetConsoleWindow())) { g_drv->getErrorMessage(err); printf("FAIL: init: %s\n", err); return 1; }
    g_drv->getDriverName(name);
    long ni, no, mn, mx, pref, gran, li, lo;
    g_drv->getChannels(&ni, &no);
    g_drv->getBufferSize(&mn, &mx, &pref, &gran);
    if (rate > 0) { ASIOError e = g_drv->setSampleRate(rate); g_drv->getErrorMessage(err); printf("setSampleRate(%.0f) -> %ld %s\n", rate, e, e ? err : ""); }
    g_drv->getSampleRate(&g_rate);
    g_size = want ? want : pref;
    printf("driver '%s' v%ld: %ld in, %ld out, buffer %ld (min %ld max %ld pref %ld gran %ld), rate %.0f\n", name, g_drv->getDriverVersion(), ni, no, g_size, mn, mx, pref, gran, g_rate);
    for (int i = 0; i < 14; i++) { ASIOChannelInfo ci = {}; ci.channel = i < 10 ? i : i - 10; ci.isInput = i < 10; g_drv->getChannelInfo(&ci); printf("  %s %ld: %s (type %ld)\n", ci.isInput ? "in " : "out", ci.channel, ci.name, ci.type); }
    for (int i = 0; i < 14; i++) { g_bufs[i].isInput = i < 10; g_bufs[i].channelNum = i < 10 ? i : i - 10; }
    static ASIOCallbacks cb = { bufferSwitch, sampleRateDidChange, asioMessage, bufferSwitchTimeInfo };
    ASIOError e = g_drv->createBuffers(g_bufs, 14, g_size, &cb);
    if (e) { g_drv->getErrorMessage(err); printf("FAIL: createBuffers %ld %s\n", e, err); return 1; }
    g_drv->getLatencies(&li, &lo);
    printf("latency in %ld frames (%.1f ms), out %ld frames (%.1f ms)\n", li, li * 1000 / g_rate, lo, lo * 1000 / g_rate);
    e = g_drv->start();
    if (e) { g_drv->getErrorMessage(err); printf("FAIL: start %ld %s\n", e, err); return 1; }
    printf("playing a 440 Hz tone on DAW 1/2 for %d s - speak into the mics...\n", seconds);
    DWORD t0 = GetTickCount();
    for (int s = 0; s < seconds; s++)
    {
        Sleep(1000);
        ASIOSamples sp; ASIOTimeStamp ts;
        g_drv->getSamplePosition(&sp, &ts);
        double secs = (GetTickCount() - t0) / 1000.0;
        printf("  t=%2.0fs switches %ld (%.0f Hz effective), position %lu, peaks dBFS:", secs, g_switches, g_switches * g_size / secs, sp.lo);
        for (int c = 0; c < 10; c++) { printf(" %.0f", 20 * log10(g_peak[c] > 1e-9f ? g_peak[c] : 1e-9f)); g_peak[c] = 0; }
        printf("\n");
    }
    g_drv->stop();
    double secs = (GetTickCount() - t0) / 1000.0;
    double eff = g_switches * g_size / secs;
    g_drv->disposeBuffers();
    g_drv->Release();
    CoUninitialize();
    bool ok = fabs(eff - g_rate) < g_rate * 0.02 && g_resets == 0;
    printf("%s: %ld switches in %.1f s = %.0f frames/s (rate %.0f), resets %ld\n", ok ? "PASS" : "FAIL", g_switches, secs, eff, g_rate, g_resets);
    return ok ? 0 : 2;
}
