#include "nremote_native.h"
#include <Windows.h>
#include <ShellScalingApi.h>
#include <algorithm>
#include <cwchar>
#include <memory>
#include <vector>
#include <new>

struct Entry { NrDisplay info{}; std::vector<NrMode> modes; };
struct NrDisplaySnapshot { std::vector<Entry> entries; HRESULT status = S_OK; };

static bool equal_mode(const NrMode& a, const NrMode& b) noexcept {
    return a.width == b.width && a.height == b.height && a.refresh_millihz == b.refresh_millihz;
}

static BOOL CALLBACK add_monitor(HMONITOR monitor, HDC, LPRECT, LPARAM value) noexcept {
    auto& snapshot = *reinterpret_cast<NrDisplaySnapshot*>(value);
    try {
        MONITORINFOEXW info{};
        info.cbSize = sizeof(info);
        if (!GetMonitorInfoW(monitor, &info)) return TRUE;
        DEVMODEW dm{};
        dm.dmSize = sizeof(dm);
        if (!EnumDisplaySettingsExW(info.szDevice, ENUM_CURRENT_SETTINGS, &dm, 0)) return TRUE;
        Entry entry;
        wcsncpy_s(entry.info.id, info.szDevice, _TRUNCATE);
        DISPLAY_DEVICEW device{};
        device.cb = sizeof(device);
        if (EnumDisplayDevicesW(info.szDevice, 0, &device, 0) && device.DeviceString[0])
            wcsncpy_s(entry.info.name, device.DeviceString, _TRUNCATE);
        else wcsncpy_s(entry.info.name, info.szDevice, _TRUNCATE);
        entry.info.x = dm.dmPosition.x;
        entry.info.y = dm.dmPosition.y;
        entry.info.current = {dm.dmPelsWidth, dm.dmPelsHeight,
            (dm.dmDisplayFrequency > 1 ? dm.dmDisplayFrequency : 60u) * 1000u};
        entry.info.primary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
        UINT dpiX = 96, dpiY = 96;
        if (FAILED(GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &dpiX, &dpiY))) {
            dpiX = 96; dpiY = 96;
        }
        entry.info.dpi_x = dpiX; entry.info.dpi_y = dpiY;
        entry.modes.push_back(entry.info.current);
        const auto orientation = dm.dmDisplayOrientation;
        for (DWORD index = 0; index < 8192; ++index) {
            DEVMODEW mode{};
            mode.dmSize = sizeof(mode);
            if (!EnumDisplaySettingsExW(info.szDevice, index, &mode, 0)) break;
            if (mode.dmBitsPerPel < 24 || mode.dmPelsWidth < 32 || mode.dmPelsHeight < 32 ||
                mode.dmPelsWidth > 16384 || mode.dmPelsHeight > 16384 || mode.dmDisplayFrequency <= 1 ||
                ((mode.dmFields & DM_DISPLAYORIENTATION) && mode.dmDisplayOrientation != orientation)) continue;
            const NrMode candidate{mode.dmPelsWidth, mode.dmPelsHeight, mode.dmDisplayFrequency * 1000u};
            if (std::none_of(entry.modes.begin(), entry.modes.end(), [&](const NrMode& m) { return equal_mode(m, candidate); }))
                entry.modes.push_back(candidate);
        }
        std::sort(entry.modes.begin(), entry.modes.end(), [](const NrMode& a, const NrMode& b) {
            if (a.width != b.width) return a.width < b.width;
            if (a.height != b.height) return a.height < b.height;
            return a.refresh_millihz < b.refresh_millihz;
        });
        entry.info.mode_count = static_cast<uint32_t>(entry.modes.size());
        snapshot.entries.push_back(std::move(entry));
        return TRUE;
    } catch (const std::bad_alloc&) { snapshot.status = E_OUTOFMEMORY; return FALSE; }
      catch (...) { snapshot.status = E_FAIL; return FALSE; }
}

NR_API int32_t nr_display_snapshot_open(NrDisplaySnapshot** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    try {
        auto snapshot = std::make_unique<NrDisplaySnapshot>();
        if (!EnumDisplayMonitors(nullptr, nullptr, add_monitor, reinterpret_cast<LPARAM>(snapshot.get())))
            return FAILED(snapshot->status) ? snapshot->status : E_FAIL;
        *out = snapshot.release();
        return S_OK;
    } catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
      catch (...) { return E_FAIL; }
}
NR_API void nr_display_snapshot_close(NrDisplaySnapshot* snapshot) { delete snapshot; }
NR_API uint32_t nr_display_count(const NrDisplaySnapshot* snapshot) {
    return snapshot ? static_cast<uint32_t>(snapshot->entries.size()) : 0;
}
NR_API int32_t nr_display_get(const NrDisplaySnapshot* snapshot, uint32_t index, NrDisplay* info) {
    if (!snapshot || !info || index >= snapshot->entries.size()) return E_INVALIDARG;
    *info = snapshot->entries[index].info;
    return S_OK;
}
NR_API int32_t nr_display_mode_get(const NrDisplaySnapshot* snapshot, uint32_t display, uint32_t index, NrMode* mode) {
    if (!snapshot || !mode || display >= snapshot->entries.size() ||
        index >= snapshot->entries[display].modes.size()) return E_INVALIDARG;
    *mode = snapshot->entries[display].modes[index];
    return S_OK;
}

NR_API int32_t nr_display_id_for_window(void* hwnd, wchar_t* id, uint32_t capacity) {
    if (!hwnd || !id || capacity < 32) return E_INVALIDARG;
    HMONITOR monitor = MonitorFromWindow(static_cast<HWND>(hwnd), MONITOR_DEFAULTTONEAREST);
    MONITORINFOEXW info{};
    info.cbSize = sizeof(info);
    if (!monitor || !GetMonitorInfoW(monitor, &info)) return E_FAIL;
    if (wcsncpy_s(id, capacity, info.szDevice, _TRUNCATE) != 0) return E_FAIL;
    return S_OK;
}