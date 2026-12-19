// SPDX-License-Identifier: GPL-2.0-only
#pragma once

namespace g25 {
// Which virtual wheel the g25vg29 service creates (HKCU value "VirtualWheel",
// read by the service from the user's hive at every start).
enum class VirtualWheel { g29, pid };

struct UserSettings {
    int rotation = 900;
    VirtualWheel virtual_wheel = VirtualWheel::g29;
    // The user left a virtual wheel mode on: the tray turns it back on at login.
    bool virtual_wheel_on = false;
};

bool supported_rotation(int degrees) noexcept;
UserSettings read_user_settings() noexcept;
bool write_user_settings(const UserSettings& settings) noexcept;
}
