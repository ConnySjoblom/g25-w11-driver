// SPDX-License-Identifier: GPL-2.0-only
#include "settings/user_settings.h"
#include <windows.h>

namespace g25 {
namespace {
constexpr wchar_t settings_path[] = L"Software\\g25-driver";

int read_dword(HKEY key, const wchar_t* name, int fallback) noexcept {
    DWORD value{};
    DWORD size = sizeof(value);
    if (RegGetValueW(key, nullptr, name, RRF_RT_REG_DWORD, nullptr, &value, &size) != ERROR_SUCCESS)
        return fallback;
    return static_cast<int>(value);
}
}

bool supported_rotation(int degrees) noexcept {
    return degrees == 180 || degrees == 360 || degrees == 540 || degrees == 900;
}

UserSettings read_user_settings() noexcept {
    UserSettings result;
    HKEY key{};
    if (RegOpenKeyExW(HKEY_CURRENT_USER, settings_path, 0, KEY_QUERY_VALUE, &key) != ERROR_SUCCESS)
        return result;
    const int rotation = read_dword(key, L"Rotation", result.rotation);
    result.virtual_wheel_on = read_dword(key, L"VirtualWheelOn", 0) != 0;
    wchar_t mode[16]{};
    DWORD mode_size = sizeof(mode);
    if (RegGetValueW(key, nullptr, L"VirtualWheel", RRF_RT_REG_SZ, nullptr, mode, &mode_size) == ERROR_SUCCESS &&
        _wcsicmp(mode, L"pid") == 0)
        result.virtual_wheel = VirtualWheel::pid;
    RegCloseKey(key);
    if (supported_rotation(rotation)) result.rotation = rotation;
    return result;
}

bool write_user_settings(const UserSettings& settings) noexcept {
    if (!supported_rotation(settings.rotation)) return false;
    HKEY key{};
    if (RegCreateKeyExW(HKEY_CURRENT_USER, settings_path, 0, nullptr, 0, KEY_SET_VALUE,
                        nullptr, &key, nullptr) != ERROR_SUCCESS)
        return false;
    const DWORD rotation = static_cast<DWORD>(settings.rotation);
    const auto a = RegSetValueExW(key, L"Rotation", 0, REG_DWORD,
                                  reinterpret_cast<const BYTE*>(&rotation), sizeof(rotation));
    const wchar_t* mode = settings.virtual_wheel == VirtualWheel::pid ? L"pid" : L"g29";
    const auto b = RegSetValueExW(key, L"VirtualWheel", 0, REG_SZ, reinterpret_cast<const BYTE*>(mode),
                                  static_cast<DWORD>((wcslen(mode) + 1) * sizeof(wchar_t)));
    const DWORD on = settings.virtual_wheel_on ? 1 : 0;
    const auto c = RegSetValueExW(key, L"VirtualWheelOn", 0, REG_DWORD,
                                  reinterpret_cast<const BYTE*>(&on), sizeof(on));
    RegCloseKey(key);
    return a == ERROR_SUCCESS && b == ERROR_SUCCESS && c == ERROR_SUCCESS;
}
}
