// Shared-memory link to the iD14 Open Driver service. Mirrors src/ID14.Core/AsioLink.cs exactly;
// change both together and bump the version.
#pragma once
#include <stdint.h>

#define ID14_LINK_MAPPING L"Global\\iD14OpenDriverAsio"
#define ID14_LINK_TICK    L"Global\\iD14OpenDriverAsioTick"
#define ID14_LINK_MAGIC   0x34314469u   /* "iD14" */
#define ID14_LINK_VERSION 1u
#define ID14_LINK_HEADER  256

#pragma pack(push, 4)
struct LinkHeader
{
    volatile uint32_t magic;          //  0
    volatile uint32_t version;        //  4
    volatile int32_t  sampleRate;     //  8  card rate while streaming, 0 = stopped (service)
    volatile int32_t  requestedRate;  // 12  rate the client asks for (client sets, service clears)
    volatile int32_t  inChannels;     // 16
    volatile int32_t  outChannels;    // 20
    volatile int32_t  ringFrames;     // 24  power of two
    volatile int32_t  clientPid;      // 28  0 = free
    volatile int64_t  inWritten;      // 32  input frames written (service)
    volatile int64_t  outWritten;     // 40  output frames written (client)
    volatile int64_t  outRead;        // 48  output frames consumed (service)
    volatile int32_t  clientActive;   // 56  client is running (client)
    volatile int32_t  playLatency;    // 60  frames in the playback pipeline (service)
    volatile int64_t  heartbeat;      // 64  incremented per input chunk (service)
    volatile uint32_t outUnderruns;   // 72  (service)
    volatile int32_t  generation;     // 76  bumped on every stream (re)start (service)
};
#pragma pack(pop)

static_assert(sizeof(LinkHeader) == 80, "LinkHeader layout must match AsioLink.cs");
