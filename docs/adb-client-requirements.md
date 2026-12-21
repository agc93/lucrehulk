# adb client requirements

lucrehulk talks to the adb **server** (default `127.0.0.1:5037`) with its own thin client of the server's text protocol, not with a third-party adb library. This page records exactly what that client must do, why a library was not used, and what would justify revisiting the choice. It reflects an evaluation done on 2026-12-19 with adb 37.0.0p1 (server protocol version 41) and a motorola edge 50 neo. The loss of `reverse`/`forward` rules on disconnect was observed separately with adb 37.0.1 and a Pixel 3a running Android 15.

The client is designed to sit behind two interfaces, `IAdbServer` and `IAdbDevice`, so replacing it later means swapping one implementation. Once they exist, those interfaces and their contract tests are the specification; this page explains the reasons.

## Required capabilities

| # | Capability | Protocol detail |
|---|---|---|
| R1 | Reachability and version | `host:version` returns `OKAY` + 4-hex length + 4-hex version (`OKAY00040029` = protocol 41). Any connection failure means "server not reachable". |
| R2 | Device list with state | `host:devices-l`, same text as `adb devices -l`. States needed: `device` (online), `offline`, `unauthorized`. Devices are identified by USB serial, never by transport id. |
| R3 | Device change stream | `host:track-devices-l` pushes the full list on every change. An **empty payload means no devices**. A disappearing device produces an `offline` update followed by an empty list. The stream ends when the server goes away; the caller reconnects with backoff. |
| R4 | Reverse add, list, remove | `host:transport:<serial>` then `reverse:forward:tcp:<device>;tcp:<host>`. Re-adding an existing rule is silent success (rebind is the default). `reverse:list-forward` returns `UsbFfs tcp:8888 tcp:8888` lines: the first column is the literal `UsbFfs`, **not** the serial, so it cannot identify a device. With no rules the protocol payload is empty (the `adb reverse --list` command prints a single blank line, as in the fixtures). `reverse:killforward:tcp:<port>` removes a rule. |
| R5 | Forward add, list, remove | `host-serial:<serial>:forward:tcp:<host>;tcp:<device>`. `host:list-forward` lists all devices' rules as `<serial> tcp:9999 tcp:9999`, so filter by serial; with no rules the payload is empty. `host-serial:<serial>:killforward:tcp:<port>` removes a rule. |
| R6 | Shell with a separate exit code | `host:transport:<serial>` then `shell,v2,raw:<command>`. Output is packets of `id(1 byte) + length(4 bytes, little-endian) + data`: id 1 stdout, 2 stderr, 3 exit code. The legacy `shell:` service merges stderr into stdout and returns no exit code, so it is not enough. |
| R7 | Literal arguments | adb has no real argv: the device shell parses one string. The client takes an argv list and quotes every argument as `'...'` with `'` replaced by `'\''`, so URLs, extras and key names containing spaces, quotes, `;` or `$(...)` reach the device literally. This is a security requirement, not a convenience: arguments come from configuration and from callers of the daemon's API, so they must never be interpreted by the device shell. |
| R8 | Framing and errors | Every request is a 4-hex-digit length followed by the payload. Replies start `OKAY` or `FAIL` (`FAIL` is followed by a length-prefixed message, for example `FAIL001dcannot rebind existing socket`). Cancellation and timeouts must be honoured on every call. |

## Behaviour the rest of the system relies on

- `reverse` and `forward` rules are lost on any adb server restart and on a physical replug (observed with adb 37.0.1 on a Pixel 3a; they persisted unchanged for 60 seconds with nothing disconnecting). The PC suspend/resume case was not tested and is assumed to behave like a disconnect. The client does not hide this: callers re-apply and read back with the list calls.
- Check commands are cheap. Measured medians on the evaluation device: `reverse --list` 8 ms, `forward --list` 5 ms, `dumpsys window | grep mCurrentFocus` 56 ms, `dumpsys power | grep mWakefulness` 64 ms. Cost is dominated by `dumpsys` on the device, not by the client.
- `adb reconnect` can leave the server unable to see a device until the server is restarted. Do not use it in code or tests. "A device vanished and never came back until the server restarted" is a real failure mode the daemon must tolerate.
- The client never starts or kills the adb server. Obtaining a running server is a separate concern (external, or a configured start command).

## Candidates evaluated (2026-12-19)

| Library | Covers | Lacks |
|---|---|---|
| `AdvancedSharpAdbClient` 3.7.17 | version, devices, track-devices, reverse and forward add/list/remove | Shell v2: no exit code, stderr merged into stdout, no real argv. Re-adding a rule throws unless `allowRebind: true` is set. |
| `patagona.AdbClient` 7.0.0 | version, devices, track-devices (as individual tuples), shell v2 with exit code and argv | Reverse and forward entirely; devices carry only serial and state; net8.0 only; frequent major-version changes. |

Neither covers R1 to R8 alone. Using both, or one plus raw protocol calls for the gap, means writing the raw client anyway. A raw client doing every capability above was about 60 lines in the spike and worked first time against the real server; the production version is expected to be a few hundred lines (framing, device list parsing, shell v2 decoding, track-devices loop).

## When to revisit

- A maintained library gains shell v2 with exit codes and argv (R6, R7) and keeps reverse/forward and track-devices (R3 to R5): adopt it behind `IAdbServer`.
- The adb server protocol changes in a way the client does not handle (protocol version other than 41, or new framing).
- The client grows well beyond a few hundred lines because of features we add (sync/push/pull, screen capture): at that point a library for those features may be worth its weight.

Test fixtures captured from a real device live in `tests/Lucrehulk.Core.Tests/Fixtures/`.
