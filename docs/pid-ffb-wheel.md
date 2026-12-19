# Virtual PID force-feedback wheel (EAC-compatible FFB)

Status: **Phases 0, 1 and 3 done**: PID Wheel Mode works from the tray in Le Mans Ultimate with EAC. **Phase 2** (all effect types) implemented, being tested on the wheel.

## Why

Easy Anti-Cheat refuses to load the unsigned `g25ff.dll` into protected games.
Le Mans Ultimate with EAC never calls the driver (no `DeviceID` in DebugView),
and CreateEffect then fails with `E_NOTIMPL`. Started without EAC (offline),
the same DLL drives the wheel cleanly: one constant-force effect, 400 updates/s,
gaps of about 4 ms.

The virtual G29 add-on does not help on its own. A local game drives it through
`g25ff.dll` too (`Register-G29FF.ps1`), so EAC blocks it the same way.

## Idea

Windows ships a generic force-feedback effect driver, `pid.dll`, signed by
Microsoft. DirectInput uses it for any HID device whose report descriptor
contains a USB HID PID (Physical Interface Device, usage page 0x0F) collection.
That is how MOZA, Simucube and OpenFFBoard bases work without a vendor DLL in
the game.

So present the G25 to games as a virtual PID wheel, and translate PID reports
into G25 commands in the bridge service, outside the game process:

```
game --DirectInput--> pid.dll (Microsoft, signed: the only FFB code in the game)
                          |  PID output and feature reports
                          v
               virtual PID wheel (HIDMaestro, UMDF)
                          |  OutputReceived / feature requests
                          v
        bridge service (own process)
          - PID effect table: create / set / start / stop / free, gain, device control
          - force synthesis (shared with g25ff: constant, ramp, periodic, conditions)
          - G25 7-byte commands over HID --> physical G25 (046D:C299)
          - G25 input (wheel, pedals, buttons, shifter) --> virtual wheel input report
        HidHide hides the physical G25 from games, so they see one wheel
```

## What exists

- The virtual G29 bridge: reads the G25, feeds a HIDMaestro device, hides the G25
  with HidHide, forwards output reports to the G25 (`G25ForceFeedbackRelay`).
- HIDMaestro 1.7.3 exposes PID FFB support: `HidDescriptorBuilder.AddPidFfbBlock`,
  `BuildMinimumViablePidFfbBlock`, `PublishPidBlockLoad`, `WritePidPool`,
  `CreateNewEffectReportId` / `BlockLoadReportId`, and notes that `pid.dll`
  needs a Joystick (usage 0x04) top-level collection, not Gamepad.
- Force synthesis and G25 command encoding in `src/directinput` and
  `src/protocol` (lg4ff port).

## Plan

### Phase 0: feasibility (no translation yet)
- [x] Read HIDMaestro's PID API (source at hifihedgehog/HIDMaestro, tag
      v1.7.3, the vendored version). The UMDF driver allocates effect block
      indexes itself inside the Create New Effect feature write (since
      v1.1.37) and serves Block Load / Pool / State from a shared section the
      bridge publishes (`PublishPidPool`, `PublishPidState`); the bridge sees
      every report on `OutputReceived`. `AddPidFfbBlock` needs a Joystick TLC.
- [x] Bridge mode `pid-probe`: create a Joystick + PID virtual wheel (1209:0001),
      log every output and feature report, forward nothing.
- [x] `pid-test` (DirectInput constant force streamed at 400 Hz, like LMU)
      against the virtual wheel: effect created, reports logged.
- [x] Le Mans Ultimate (launched through Steam): wheel listed and bound,
      FFB reports arrive. Device reset + gain 255, Set Effect (constant,
      duration infinite, gain 255, direction 8191 = 90 deg on the first axis),
      Effect Operation start solo with loop count 255, then Set Constant Force
      at 400 Hz with magnitudes over the full -10000..10000 range; stop and
      reset on leaving the car. **Go.**

Findings for Phase 1:
- Set Constant Force arrives with effect block index 0 while the effect was
  created as block 1; map it to the playing constant effect.
- Direction comes as a PID polar value (0..32767 over 360 deg); 8191 is
  90 deg, the +X axis. Work out the sign convention against a known push.
- The G25 may send no input report until it moves; the bridge now holds the
  virtual wheel centred until the first report.
- DirectInput flags X and Y as actuators (SharpDX's
  GetObjects(ForceFeedbackActuator) filter does not find them).

### Phase 1: constant force (enough for LMU)
- [x] libg25 0.2.0 `g25_cmd_constant_force`. (Full synthesis stays in
      `g25ff.dll` until Phase 2 needs it in the bridge.)
- [x] PID effect table in the bridge (`PidForceFeedback`): Set Effect, Set
      Constant Force, Effect Operation, Block Free, Device Control, Device
      Gain. Create New Effect / Block Load are answered by the HIDMaestro driver.
- [x] Output loop: G25 slot-0 constant force from the playing constant
      effects, written only when the 8-bit level changes plus a 1 s refresh.
- [x] Input: G25 axes and buttons forwarded to the virtual wheel.
- [x] Per-second stats (game updates, G25 writes, force range).
- [x] Sign: `pid-test --push` turns the wheel right both through `g25ff.dll`
      (`--g25`) and through `pid-wheel`; default matches, `--invert-ffb` flips.

Result (2026-12-19): LMU launched through Steam with EAC, steering bound to
the virtual wheel, `pid-wheel` at full gain: force feedback felt good. About
4 minutes driving: 400 game updates/s, median 320 G25 writes/s, force over the
full range; LMU's own output reached +-100% in 45 of 228 seconds (in-game
strength 100%), so lower LMU's FFB strength if it feels clipped.

### Phase 2: full effect set
- [x] `PidEffectEngine`: every PID report the HIDMaestro descriptor declares
      (Set Effect, Envelope, Condition, Periodic, Constant, Ramp, Custom Force
      Data / Set Custom Force, Effect Operation, Block Free, Device Control,
      Device Gain).
- [x] g25ff.dll's slot layout: slot 0 = sum of constant, ramp, square, sine,
      triangle, sawtooth and custom forces with envelopes (computed in the
      bridge); slot 1 = strongest spring; slot 2 = strongest damper or inertia;
      slot 3 = strongest friction (G25 hardware conditions, libg25 0.3.0
      encoders). Condition slots use g25ff's start / update / stop rule.
- [x] Block 0: pid.dll writes type-specific parameters to block 0 and names
      the effect, if at all, afterwards (Set Effect / Effect Operation; PadForge
      sees the same). A block-0 write lands at once on the last effect of that
      kind (LMU's streamed constant force) and moves to the effect named within
      10 ms, undoing the guess.
- [x] `pid-selftest` (run by CI) checks the engine against these patterns.
- [ ] On the wheel: `pid-test --effect all` with `pid-wheel` running, then
      games with springs/dampers.

### Phase 3: packaging
- [x] Service: `Mode` "g29" / "pid" (tray `HKCU\Software\g25-driver\VirtualWheel`
      wins over `config.json`), runs `pid-wheel` with the stop event, the
      user's SID (live rotation) and `%ProgramData%\g25vg29\pid-wheel.log`;
      `FfbGainPercent`, `InvertFfb`. Status pipe reports `mode`.
- [x] `pid-wheel`: service status lines (`Creating virtual wheel:`, `Bridge is
      running`, telemetry with ffbHz), shared G25 writer lock, live range.
- [x] Tray: "PID Wheel Mode" and "G29 Mode" entries; picking one restarts the
      service in that mode, clicking the checked one turns it off.
- [x] Device renamed "G25 PID Wheel" (was "(probe)"): rebind once.
- [x] Tray remembers the mode (`VirtualWheelOn`) and turns it back on at
      login once the G25 is ready.
- [x] Validate the tray / service flow on the test PC.
      - [x] PID Wheel Mode from the tray: service runs pid-wheel, LMU with EAC
            drives it (7.5 min, 400 updates/s, ~330 G25 writes/s), tray
            rotation (540 deg) applied at start.
      - [x] Mode comes back on after a reboot.
      - [x] Rotation change while the mode is on (applied live, visible in LMU).
      - [x] Switching between PID and G29 mode.
- [x] Worker log off by default (`config.json` `"Log": true`, or `pid-wheel --log`).
- [x] Docs (virtual-g29/README.md).
- [x] Installer stops a running bridge before replacing files and starts it
      again afterwards (was: "DeleteFile failed; code 5" on clrjit.dll).
      Validated: installing over a running PID Wheel Mode works.
- [x] Device name also written to the user's hive (the service runs as
      SYSTEM; LMU kept showing the old "G25 PID Wheel (probe)"). Validated.

## Risks and unknowns

1. HIDMaestro's UMDF driver is signed with a locally trusted test certificate.
   It never loads into the game, so EAC is not expected to care, but this is
   unverified until the Phase 0 LMU test.
2. Games see a generic wheel (no built-in controller profile), so bindings are
   manual.
3. HIDMaestro's PID support depth: only its symbol names are known so far.
4. Added latency of one process hop, expected 1-2 ms.
