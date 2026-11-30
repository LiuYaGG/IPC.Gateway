#include <cmath>
#include <cstdint>
#include <mutex>
#if defined(_WIN32)
#include <windows.h>
#if defined(_WIN64)
#include "fwlib64.h"
#else
#include "fwlib32.h"
#endif
#define IPC_EXPORT extern "C" __declspec(dllexport)
#else
#include "fwlib32.h"
#define IPC_EXPORT extern "C" __attribute__((visibility("default")))
#endif

// Only fixed-width scalar fields cross into .NET. SDK structure packing and
// the CNC family's program-number ABI are determined by the vendor headers.
namespace {
std::mutex lifecycle;
unsigned sessions = 0;
#if defined(_WIN32)
#define IPC_SDKCALL WINAPI
#else
#define IPC_SDKCALL
#endif
// The width used for the SDK alarm word varies between target headers.
template<class R, class H, class T>
int alarm_mask(R (IPC_SDKCALL *read)(H, T*), unsigned short h, double* result)
{
    T mask{};
    const int rc = read(h, &mask);
    if (rc == EW_OK) result[0] = static_cast<std::uint32_t>(mask);
    return rc;
}
}

IPC_EXPORT int ipc_focas_open(const char* host, unsigned short port, int timeout, unsigned short* handle)
{
    std::lock_guard<std::mutex> lock(lifecycle);
#ifndef _WIN32
    if (sessions == 0) {
        static char log_path[] = "/dev/null";
        const int rc = cnc_startupprocess(0, log_path);
        if (rc != EW_OK) return rc;
    }
#endif
    const int rc = cnc_allclibhndl3(host, port, timeout, handle);
    if (rc == EW_OK) ++sessions;
#ifndef _WIN32
    else if (sessions == 0) cnc_exitprocess();
#endif
    return rc;
}

IPC_EXPORT int ipc_focas_close(unsigned short h)
{
    std::lock_guard<std::mutex> lock(lifecycle);
    const int rc = cnc_freelibhndl(h);
    if (sessions > 0) --sessions;
#ifndef _WIN32
    if (sessions == 0) cnc_exitprocess();
#endif
    return rc;
}

IPC_EXPORT int ipc_focas_read(unsigned short h, int group, int parameter, double* result)
{
    if (group >= 16 && group <= 25 && parameter >= 0 && parameter <= 65535) {
        IODBPMC range{};
        const auto address = static_cast<unsigned short>(parameter);
        const int rc = pmc_rdpmcrng(h, static_cast<short>(group - 16), 0, address, address, 9, &range);
        if (rc == EW_OK) result[0] = static_cast<unsigned char>(range.u.cdata[0]);
        return rc;
    }
    switch (group) {
    case 0: {
        ODBST s{};
        int rc = cnc_statinfo(h, &s);
        if (rc != EW_OK) return rc;
        result[0] = s.aut; result[1] = s.run; result[2] = s.motion; result[3] = s.mstb;
        result[4] = s.emergency; result[5] = s.alarm; result[6] = s.edit;
        return EW_OK;
    }
    case 1: {
        ODBSPEED speed{};
        int rc = cnc_rdspeed(h, -1, &speed);
        if (rc != EW_OK) return rc;
        result[0] = speed.actf.data * std::pow(10.0, -speed.actf.dec);
        result[1] = speed.acts.data * std::pow(10.0, -speed.acts.dec);
        return EW_OK;
    }
    case 2: {
        ODBPRO program{};
        int rc = cnc_rdprgnum(h, &program);
        if (rc != EW_OK) return rc;
        result[0] = program.data;
        result[1] = program.mdata;
        return EW_OK;
    }
    case 3: {
        ODBSEQ seq{};
        int rc = cnc_rdseqnum(h, &seq);
        if (rc == EW_OK) result[0] = seq.data;
        return rc;
    }
    case 4: {
        if (parameter < 1 || parameter > MAX_AXIS) return EW_NUMBER;
        short count = static_cast<short>(parameter);
        ODBPOS axes[MAX_AXIS]{};
        int rc = cnc_rdposition(h, -1, &count, axes);
        if (rc != EW_OK) return rc;
        if (count < parameter) return EW_NUMBER;
        const auto& p = axes[parameter - 1];
        const POSELM* fields[] = { &p.abs, &p.mach, &p.rel, &p.dist };
        for (int i = 0; i < 4; ++i) result[i] = fields[i]->data * std::pow(10.0, -fields[i]->dec);
        return EW_OK;
    }
    case 5: {
        ODBM macro{};
        int rc = cnc_rdmacro(h, static_cast<short>(parameter), 10, &macro);
        if (rc != EW_OK) return rc;
        if (macro.mcr_val == 0 && macro.dec_val == -1) return EW_DATA;
        result[0] = macro.mcr_val * std::pow(10.0, -macro.dec_val);
        return EW_OK;
    }
    case 6: return alarm_mask(cnc_alarm2, h, result);
    default: return EW_NUMBER;
    }
}
