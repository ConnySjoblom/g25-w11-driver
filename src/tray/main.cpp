// SPDX-License-Identifier: GPL-2.0-only
#include "device/g25_device.h"
#include "settings/user_settings.h"
#include "protocol/logitech_protocol.h"
#include "tray/virtual_g29.h"
#include "tray/resource.h"

#include <algorithm>
#include <optional>
#include <shellapi.h>
#include <string>

namespace {
using namespace g25;
constexpr UINT tray_callback = WM_APP + 1;
constexpr UINT timer_id = 1;
constexpr UINT icon_id = 1;
constexpr UINT cmd_rotation_base = 100;
constexpr UINT cmd_exit = 301;
constexpr UINT cmd_vg29_toggle = 302;      // G29 mode
constexpr UINT cmd_pid_toggle = 303;       // PID wheel mode
constexpr UINT service_timer_id = 2;   // drives a pending mode change
constexpr UINT watch_timer_id = 3;     // abandoned-writer watch, resume at login
constexpr int rotations[]{180, 360, 540, 900};
UINT taskbar_created{};
NOTIFYICONDATAW icon{};
UserSettings settings;
std::wstring status = L"Starting...";
std::wstring applied_path;
std::wstring pending_path;
int applied_rotation{};
bool g25_present{};   // a physical G25 was enumerable at the last check (hidden by HidHide in G29 mode)
// A mode change the service cannot take right away (it is starting or
// stopping): the service timer finishes it. stop = turn off; start_mode = stop
// whatever runs, then start pending_mode.
enum class Pending { none, stop, start_mode };
Pending pending{Pending::none};
VirtualWheel pending_mode{VirtualWheel::g29};
bool stop_requested{};      // ControlService(STOP) accepted for the pending change
int pending_polls{};
bool resume_at_login{};     // the last session left a mode on: start it once the G25 is ready
ULONGLONG resume_deadline{};   // ...or after this tick count, G25 or not (a leftover HidHide cloak hides it)
enum class ApplyResult { complete, retry, retry_slow };

void add_icon(HWND window) {
    icon = {};
    icon.cbSize = sizeof(icon);
    icon.hWnd = window;
    icon.uID = icon_id;
    icon.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    icon.uCallbackMessage = tray_callback;
    icon.hIcon = LoadIconW(GetModuleHandleW(nullptr), MAKEINTRESOURCEW(IDI_G25_CONTROL));
    wcscpy_s(icon.szTip, L"G25 Control");
    Shell_NotifyIconW(NIM_ADD, &icon);
    icon.uVersion = NOTIFYICON_VERSION_4;
    Shell_NotifyIconW(NIM_SETVERSION, &icon);
}

ApplyResult apply_to_wheel() {
    try {
        const auto devices = enumerate_wheels();
        const auto found = std::find_if(devices.begin(), devices.end(), [](const DeviceInfo& info) {
            return info.vid == logitech_vid && identify_model(info.pid, info.revision) == Model::g25;
        });
        g25_present = found != devices.end();
        if (found == devices.end()) {
            // While G29 mode is on, the bridge hides the physical G25 from other
            // processes (HidHide), so not seeing it here is normally expected -
            // unless the bridge itself reports the wheel stopped responding.
            status = L"G25 not connected";
            if (vg29::presence() == vg29::Presence::installed) {
                const auto vs = vg29::status();
                const bool up = vs.run == vg29::RunState::running || vs.run == vg29::RunState::starting;
                if (up) {
                    const bool pid = vs.mode_known ? vs.pid_mode : settings.virtual_wheel == VirtualWheel::pid;
                    const std::wstring name = pid ? L"PID wheel mode" : L"G29 mode";
                    if (vs.wheel_lost) status = name + L" - G25 disconnected";
                    else status = name + L" active - " + std::to_wstring(settings.rotation) + L" deg";
                }
            }
            applied_path.clear();
            pending_path.clear();
            applied_rotation = 0;
            return ApplyResult::complete;
        }
        if (found->pid != g25_pid) {
            require_g25_writer(*found, true);
            WriterLock lock;
            HidTransport transport(*found, Access::write);
            transport.send(stop_all());
            transport.send(disable_autocenter());
            transport.send(native_mode());
            status = L"Switching to G25 mode...";
            applied_path.clear();
            pending_path.clear();
            return ApplyResult::retry;
        }
        if (applied_path == found->path && applied_rotation == settings.rotation) {
            status = L"G25 ready - " + std::to_wstring(settings.rotation) + L" deg";
            pending_path.clear();
            return ApplyResult::complete;
        }
        // A game (its g25ff.dll) or the bridge holds the wheel. Do NOT write from
        // here - sending SET_RANGE / STOP_ALL / F5 mid-session yanks the wheel
        // off centre. The holder watches HKCU\Software\g25-driver and applies the
        // new range live (SET_RANGE only); we just reconcile once the game exits.
        if (!WriterLock::available()) {
            status = L"G25 in use - " + std::to_wstring(settings.rotation) + L" deg";
            pending_path.clear();
            return ApplyResult::retry_slow;
        }
        if (pending_path != found->path) {
            pending_path = found->path;
            status = L"Waiting for G25 calibration...";
            return ApplyResult::retry;
        }
        require_g25_writer(*found, false);
        WriterLock lock;
        HidTransport transport(*found, Access::write);
        transport.send(set_range(settings.rotation));
        transport.send(stop_all());
        transport.send(disable_autocenter());
        applied_path = found->path;
        pending_path.clear();
        applied_rotation = settings.rotation;
        status = L"G25 ready - " + std::to_wstring(settings.rotation) + L" deg";
        return ApplyResult::complete;
    } catch (...) {
        status = L"G25 busy - retrying";
        return ApplyResult::retry_slow;
    }
}

// The mode the user sees as on: a pending change wins, then what the service
// runs (its own report, or what we asked for while it cannot say yet).
std::optional<VirtualWheel> current_mode() {
    if (pending == Pending::start_mode) return pending_mode;
    if (pending == Pending::stop) return std::nullopt;
    const auto st = vg29::status();
    if (st.run != vg29::RunState::running && st.run != vg29::RunState::starting) return std::nullopt;
    if (st.run == vg29::RunState::running && st.mode_known)
        return st.pid_mode ? VirtualWheel::pid : VirtualWheel::g29;
    return settings.virtual_wheel;
}

void begin_pending(HWND window, Pending what) {
    pending = what;
    stop_requested = false;
    pending_polls = 0;
    SetTimer(window, service_timer_id, 500, nullptr);
}

// Service timer: finish a pending change once the service can take it.
void drive_pending(HWND window) {
    const auto st = vg29::status();
    if (st.run == vg29::RunState::stopped) {
        if (pending == Pending::start_mode) vg29::start();
        pending = Pending::none;
    } else if (st.run == vg29::RunState::running && !stop_requested) {
        stop_requested = vg29::stop();    // retried next tick if it was refused
    }
    // starting / stopping: wait for it to settle.
    if (pending != Pending::none && ++pending_polls > 120) {   // 60 s
        pending = Pending::none;
        status = L"Could not change modes: the service did not respond";
    }
    if (pending == Pending::none) {
        KillTimer(window, service_timer_id);
        SetTimer(window, timer_id, 2000, nullptr);   // refresh the status line
    }
}

// A writer that died holding the output mutex (a game that crashed or exited
// without releasing DirectInput, a killed bridge worker) never stopped its
// forces. Zero the wheel. Nothing else would until the next replug.
void stop_abandoned_forces() {
    if (WriterLock::probe() != WriterLock::LockState::abandoned) return;
    try {
        const auto devices = enumerate_wheels();
        for (const auto& info : devices) {
            if (info.vid != logitech_vid || info.pid != g25_pid || identify_model(info.pid, info.revision) != Model::g25)
                continue;
            require_g25_writer(info, false);
            WriterLock lock;
            HidTransport transport(info, Access::write);
            transport.send(stop_all());
            transport.send(disable_autocenter());
            status = L"Stopped forces left on the G25 by a closed game";
            break;
        }
    } catch (...) {
        // The wheel is hidden (HidHide) or busy again: its new holder resets it.
    }
}

void watch_tick(HWND window) {
    stop_abandoned_forces();
    if (resume_at_login && GetTickCount64() >= resume_deadline) {
        // No G25 seen in time. Start anyway: the service reverts a leftover
        // HidHide cloak, which may be what is hiding the wheel.
        resume_at_login = false;
        if (pending == Pending::none && vg29::status().run == vg29::RunState::stopped) {
            vg29::start();
            SetTimer(window, timer_id, 2000, nullptr);
        }
    }
}

void apply_or_retry(HWND window) {
    const auto result = apply_to_wheel();
    // Turn the remembered mode back on once the G25 is in native mode and set up.
    if (resume_at_login && result == ApplyResult::complete && g25_present) {
        resume_at_login = false;
        if (vg29::status().run == vg29::RunState::stopped) {
            vg29::start();
            SetTimer(window, timer_id, 2000, nullptr);
            return;
        }
    }
    switch (result) {
    case ApplyResult::retry:      SetTimer(window, timer_id, 1000, nullptr); break;
    case ApplyResult::retry_slow: SetTimer(window, timer_id, 4000, nullptr); break; // e.g. wheel held by a game
    case ApplyResult::complete:   KillTimer(window, timer_id); break;
    }
}

void show_menu(HWND window) {
    settings = read_user_settings();
    apply_or_retry(window);   // refresh the status line (G25 / G29 mode) on open
    HMENU menu = CreatePopupMenu();
    HMENU rotation_menu = CreatePopupMenu();
    AppendMenuW(menu, MF_STRING | MF_DISABLED, 0, status.c_str());

    const bool vg29_installed = vg29::presence() == vg29::Presence::installed;
    bool vg29_on = false;
    bool pid_on = false;
    if (vg29_installed) {
        const auto mode = current_mode();
        pid_on = mode == VirtualWheel::pid;
        vg29_on = mode == VirtualWheel::g29;
    }

    AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    for (UINT i = 0; i < std::size(rotations); ++i) {
        const auto text = std::to_wstring(rotations[i]) + L" deg";
        AppendMenuW(rotation_menu, MF_STRING | (settings.rotation == rotations[i] ? MF_CHECKED : 0),
                    cmd_rotation_base + i, text.c_str());
    }
    AppendMenuW(menu, MF_POPUP, reinterpret_cast<UINT_PTR>(rotation_menu), L"Maximum rotation");

    if (vg29_installed) {
        // Starting G29 mode without a G25 just churns the service (worker can't
        // find the wheel, gives up after retries). Block it until one is plugged.
        const bool any_on = vg29_on || pid_on;
        const bool blocked = !any_on && !g25_present;
        AppendMenuW(menu, MF_STRING | (pid_on ? MF_CHECKED : 0) | (blocked ? MF_GRAYED : 0),
                    cmd_pid_toggle, blocked ? L"PID Wheel Mode (connect the G25 first)"
                                            : L"PID Wheel Mode (local games, works with anti-cheat)");
        AppendMenuW(menu, MF_STRING | (vg29_on ? MF_CHECKED : 0) | (blocked ? MF_GRAYED : 0),
                    cmd_vg29_toggle, blocked ? L"G29 Mode (connect the G25 first)" : L"G29 Mode (GeForce NOW)");
    }

    AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(menu, MF_STRING, cmd_exit, L"Exit");
    POINT point{};
    GetCursorPos(&point);
    SetForegroundWindow(window);
    TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, point.x, point.y, 0, window, nullptr);
    DestroyMenu(menu);
}

LRESULT CALLBACK window_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam) {
    if (message == taskbar_created) { add_icon(window); return 0; }
    switch (message) {
    case WM_CREATE:
        settings = read_user_settings();
        resume_at_login = settings.virtual_wheel_on && vg29::presence() == vg29::Presence::installed;
        resume_deadline = GetTickCount64() + 30'000;
        add_icon(window);
        SetTimer(window, watch_timer_id, 3000, nullptr);
        PostMessageW(window, WM_TIMER, timer_id, 0);
        return 0;
    case WM_TIMER:
        if (wparam == timer_id) apply_or_retry(window);
        if (wparam == service_timer_id) drive_pending(window);
        if (wparam == watch_timer_id) watch_tick(window);
        return 0;
    case WM_DEVICECHANGE:
        applied_path.clear();
        pending_path.clear();
        applied_rotation = 0;
        SetTimer(window, timer_id, 500, nullptr);
        return 0;
    case tray_callback:
        if (LOWORD(lparam) == WM_CONTEXTMENU || LOWORD(lparam) == WM_RBUTTONUP ||
            LOWORD(lparam) == NIN_SELECT || LOWORD(lparam) == NIN_KEYSELECT)
            show_menu(window);
        return 0;
    case WM_COMMAND: {
        const UINT command = LOWORD(wparam);
        if (command >= cmd_rotation_base && command < cmd_rotation_base + std::size(rotations)) {
            settings.rotation = rotations[command - cmd_rotation_base];
            applied_rotation = 0;
            pending_path = applied_path;
            (void)write_user_settings(settings);
            apply_or_retry(window);
            // When a game holds the wheel we don't (and mustn't) write here: the
            // holder - g25ff.dll locally, or the bridge worker in G29 mode -
            // watches this registry value and applies SET_RANGE live. Do NOT
            // bounce the g25vg29 service; that drops the virtual G29 mid-game.
        } else if (command == cmd_vg29_toggle || command == cmd_pid_toggle) {
            const auto wanted = command == cmd_pid_toggle ? VirtualWheel::pid : VirtualWheel::g29;
            const auto shown = current_mode();     // what the menu showed as checked
            const auto st = vg29::status();
            resume_at_login = false;               // the user decides from here
            if (shown == wanted) {
                // Clicking the checked mode turns it off (also cancels a pending switch).
                settings.virtual_wheel_on = false;
                (void)write_user_settings(settings);
                begin_pending(window, Pending::stop);
            } else if (!shown && !g25_present && st.run == vg29::RunState::stopped) {
                status = L"Connect the G25 before enabling a virtual wheel";
            } else {
                settings.virtual_wheel = wanted;
                settings.virtual_wheel_on = true;     // turned back on at the next login
                (void)write_user_settings(settings);  // the service reads it at start
                if (st.run == vg29::RunState::stopped && pending == Pending::none) {
                    vg29::start();
                } else {
                    pending_mode = wanted;
                    begin_pending(window, Pending::start_mode);
                }
            }
            // The wheel comes and goes as the bridge cloaks/uncloaks it; refresh
            // the status line even if no device broadcast arrives.
            SetTimer(window, timer_id, 2000, nullptr);
        } else if (command == cmd_exit) {
            DestroyWindow(window);
        }
        return 0;
    }
    case WM_DESTROY:
        KillTimer(window, timer_id);
        KillTimer(window, service_timer_id);
        KillTimer(window, watch_timer_id);
        Shell_NotifyIconW(NIM_DELETE, &icon);
        PostQuitMessage(0);
        return 0;
    default: return DefWindowProcW(window, message, wparam, lparam);
    }
}
}

int WINAPI WinMain(HINSTANCE instance, HINSTANCE, LPSTR, int) {
    const HANDLE instance_lock = CreateMutexW(nullptr, FALSE, L"Local\\g25-control-tray-v1");
    if (!instance_lock) return 1;
    if (GetLastError() == ERROR_ALREADY_EXISTS) { CloseHandle(instance_lock); return 0; }
    const wchar_t class_name[] = L"G25ControlTrayWindow";
    taskbar_created = RegisterWindowMessageW(L"TaskbarCreated");
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = window_proc;
    wc.hInstance = instance;
    wc.lpszClassName = class_name;
    wc.hIcon = LoadIconW(instance, MAKEINTRESOURCEW(IDI_G25_CONTROL));
    wc.hIconSm = wc.hIcon;
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    if (!RegisterClassExW(&wc)) { CloseHandle(instance_lock); return 1; }
    const HWND window = CreateWindowExW(0, class_name, L"G25 Control", WS_OVERLAPPED,
                                        0, 0, 0, 0, nullptr, nullptr, instance, nullptr);
    if (!window) { CloseHandle(instance_lock); return 1; }
    MSG message{};
    while (GetMessageW(&message, nullptr, 0, 0) > 0) {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    CloseHandle(instance_lock);
    return static_cast<int>(message.wParam);
}
