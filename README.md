# lucrehulk

Lucrehulk keeps Android devices (phones and tablets used as dashboards, teleprompters and similar) in a known state while you need them. You describe *modes* in a configuration file: which devices, which states to hold (screen awake, `adb reverse` rules, a given app in the foreground, a system setting) and what to do when the mode ends. A small user daemon, `lucrehulkd`, talks to the adb server, applies the states, re-checks them on an interval and whenever a device reconnects, and ends the mode when its lease runs out. The `lucrehulk` command-line tool starts and stops modes and sends one-off commands to the daemon over a Unix socket. The one-off commands (`devices`, `status`, `wake`, `sleep`, `home`, `close`, `key`, `launch`) also work without the daemon; see [Using lucrehulk without the daemon](#using-lucrehulk-without-the-daemon).

> Linux only.

## Requirements

- `adb` and a running adb server that can see your devices (USB debugging enabled and authorised on each device). `lucrehulkd` talks to the adb *server* on `127.0.0.1:5037` by default; it does not start or stop one on its own unless you give it a start command (see [Running the adb server](#running-the-adb-server)).
- Devices that a mode keeps an app on must not show a lock screen: set the screen lock to "None" (a "Swipe" lock still shows a lock screen), or use Smart Lock or an equivalent that keeps the device unlocked while it is in use. While the lock screen (or the pulled-down notification shade) has focus, an app cannot be brought to the front, so a `foreground` state cannot hold; the daemon then does not launch anything and shows "the device is locked or the notification shade has focus" as the device's last error until it is unlocked.
- A systemd user session is the intended way to run the daemon, but any way of running `lucrehulkd` with `XDG_RUNTIME_DIR` set works.
- .NET is not needed to run the published binaries; they are self-contained. To build from source you need the .NET 10 SDK.

## Install

Publish both programs (the profile is built into the projects; see [Building](#building)):

```sh
dotnet publish src/Lucrehulk.Daemon -c Release -o ~/.local/lib/lucrehulk/daemon
dotnet publish src/Lucrehulk.Cli -c Release -o ~/.local/lib/lucrehulk/cli
ln -s ~/.local/lib/lucrehulk/daemon/lucrehulkd ~/.local/bin/lucrehulkd
ln -s ~/.local/lib/lucrehulk/cli/lucrehulk ~/.local/bin/lucrehulk
```

The output is a folder of files (the executable plus the runtime and libraries), not a single file, so keep each folder together and link to the executable rather than copying it alone.

## Quick start

1. Find your device serials with `adb devices -l`.
2. Create `~/.config/lucrehulk/config.toml` from [`examples/config.toml`](examples/config.toml) and edit the serials and modes.
3. Install the user unit and start the daemon:

   ```sh
   install -Dm644 examples/systemd/lucrehulkd.service ~/.config/systemd/user/lucrehulkd.service
   systemctl --user daemon-reload
   systemctl --user enable --now lucrehulkd
   journalctl --user -u lucrehulkd -f
   ```

   If you want systemd to run the adb server as well, also install [`examples/systemd/lucrehulk-adb.service`](examples/systemd/lucrehulk-adb.service) (optional, untested; read its header first).
4. Try it:

   ```sh
   lucrehulk devices                       # configured devices and whether they are online
   lucrehulk mode start ddu --lease 2h     # apply the mode's states, keep them for 2 hours
   lucrehulk status
   lucrehulk mode action teleprompter next # run a named action of an active mode
   lucrehulk mode stop ddu                 # run the end actions now
   ```

## Configuration

The daemon reads, in this order, with later sources overriding earlier ones:

1. Every `*.toml`, `*.json`, `*.yaml` and `*.yml` file in `$XDG_CONFIG_HOME/lucrehulk/` (default `~/.config/lucrehulk/`), in file-name order.
2. Environment variables starting with `LUCREHULK_`, with `__` between sections: `LUCREHULK_ADB__PORT=5038`, `LUCREHULK_DAEMON__CHECK_INTERVAL=30s`.
3. Command-line arguments of `lucrehulkd`, with `:` between sections: `lucrehulkd --adb:port=5038 --daemon:check_interval=30s` (in the systemd unit, append them to `ExecStart`). They only set lucrehulk options; web-server settings such as `--urls` are ignored.

The configuration is read once at start; restart the daemon after changing it. Unknown keys are ignored. A malformed file or an invalid value makes the daemon exit with status 1 and a message naming the file or key path. Keys are `snake_case`; durations are a positive number followed by `s`, `m` or `h` (`10s`, `1.5m`, `2h`).

[`examples/config.toml`](examples/config.toml) is a complete, commented example in TOML; the same structure works in JSON and YAML.

### `[adb]`

| Key | Default | Meaning |
|---|---|---|
| `host` | `127.0.0.1` | Host of the adb server. |
| `port` | `5037` | Port of the adb server. |
| `start_command` | unset | Argv list (no shell) run to start the adb server when it is not reachable. See below. |

### `[daemon]`

| Key | Default | Meaning |
|---|---|---|
| `check_interval` | `10s` | How often each active mode re-checks its online devices. Between `1s` and `24h`. |

### `[devices.<name>]`

The name is what you type on the command line. It must not contain `:`.

| Key | Default | Meaning |
|---|---|---|
| `serial` | required | The device's adb serial. Must be unique across devices. Devices are always identified by serial, never by adb transport id. |
| `tags` | `[]` | Free-form labels. Accepted but not used for anything. |

### `[modes.<name>]`

The name must not contain `:`.

| Key | Default | Meaning |
|---|---|---|
| `devices` | required | List of device names; at least one, each must exist under `[devices]`. |
| `check_interval` | `[daemon]` value | Per-mode override of the check interval. |
| `keep` | required | Array of states to hold, applied in order; at least one. |
| `end` | `[]` | Array of actions run on each device when the mode ends, in order. |
| `actions` | `{}` | Table of named actions, run with `lucrehulk mode action`. Names must not contain `:`. |
| `on_return_after_end` | `none` | `none` or `run_end_actions`. See [Pending ends](#pending-ends). |
| `return_window` | `30m` | How long after a mode ends a returning device still gets its end actions. At most 3650 days (`87600h`). |

A `keep` entry is `[[modes.<name>.keep]]` with a `state`:

| `state` | Extra keys | Held when |
|---|---|---|
| `awake` | | The device is awake (not asleep, dozing or dreaming). Applied with `KEYCODE_WAKEUP`. |
| `asleep` | | The device is asleep. Applied with `KEYCODE_SLEEP`. |
| `reverse` | `ports` (required, list of `tcp:<port>`) | Each `adb reverse tcp:<port> tcp:<port>` rule exists. |
| `forward` | `ports` (required, list of `tcp:<port>`) | Each `adb forward tcp:<port> tcp:<port>` rule exists. |
| `foreground` | `launch` (required), `focus` | The app has focus: by default any activity of `launch.component`'s package, or what `focus` names. When it is not, the launch is run and the daemon waits up to 3 seconds for the app to come to the front before reporting that the state did not hold. A launch without `component` and without `focus` cannot be checked, so it is run on every check. |
| `setting` | `namespace` (`system`, `secure` or `global`), `key`, `value` (all required) | `settings get <namespace> <key>` equals `value`. The original value is saved and restored when the mode ends; a key that was unset is deleted again. |

**What counts as in the foreground.** The app must have focus on at least one display, so on a foldable either screen counts. Many apps are launched through one activity and then show another, so by default any activity of the launched package counts. Set `focus` to be stricter or to name the app yourself:

- `focus = "com.example.app/.DashActivity"`: only that activity counts. Use it if the app can fall back to another of its own screens (a connection screen, say) and you want it relaunched. It must be a screen the app actually ends up on after the launch, or the state never holds.
- `focus = "org.mozilla.firefox"`: any activity of that package counts. This is how to make a launch with only an `action` (for example a `VIEW` intent with a `data` URL) checkable.

**Give an action-only launch a `focus` in a `foreground` state.** Without one it can never be checked, so it is launched again at every check: a browser showing a URL reloads it every `check_interval` (every 10 seconds by default), and with `force_stop` the app restarts each time. `end` entries and named actions run once, so they need no `focus`.

An `end` entry or a named action is a table with an `action` of `wake`, `sleep`, `home`, `close` (optionally with `package = "com.example.app"`, and `now = true` to force-stop at once; see [Home and close](#home-and-close)), `key` (with `key = "KEYCODE_..."`) or `launch` (with `launch = {...}`): every one-off device command (`wake`, `sleep`, `home`, `close`, `key`, `launch`) is also valid as an `end` entry or a named action. If `action` is omitted, an entry with `key` sends that key and an entry with only `launch` launches it.

A `launch` table has:

| Key | Default | Meaning |
|---|---|---|
| `component` | unset | `package/.Activity` or `package/package.Activity`. |
| `action` | unset | An intent action. |
| `data` | unset | An intent data URI. |
| `extras` | `{}` | String extras, `{ key = "value" }`. |
| `force_stop` | `false` | Force-stop the app before launching it. |

On a `foreground` state, `force_stop = true` restarts the app every time the daemon finds it not in front, that is whenever something else has taken focus at a check (another app or a system dialog, or with a `focus` activity, another screen of the same app). Leave it off unless the app really needs a clean start.

### What is validated

At start the daemon checks, and exits with status 1 and a message naming the key path of every problem if any check fails:

- Durations parse; `check_interval` (global and per mode) is between 1 second and 24 hours; `return_window` is at most 3650 days; every device has a unique, non-empty `serial`; device, mode and action names contain no `:`.
- Every mode names at least one device, all of which exist, and has at least one `keep` entry with a known `state`. `on_return_after_end` is `none` or `run_end_actions`.
- `reverse` and `forward` have a non-empty `ports` list, each entry of the form `tcp:<port>` with a port from 1 to 65535.
- `foreground` has a `launch`; every `launch` (in `keep`, `end` and named actions) has a `component` or an `action`; a component is `package` or `package/Activity` made of letters, digits, `_`, `.` and `$`; an action and every extras key use letters, digits, `_` and `.`; none may start with `-`.
- `setting` has `namespace` (`system`, `secure` or `global`), `key` (letters, digits, `_`, `.`) and `value`.
- Every `end` entry and named action is `wake`, `sleep`, `home`, `close` (with an optional `package` that is an Android package name: a letter first, then letters, digits and `_`, with at least one `.`, and not `com.android.systemui`, which is never closed; and an optional `now`, true or false), `key` (with `key` matching `KEYCODE_` followed by capitals, digits or `_`) or `launch` (with a valid `launch`); without `action`, an entry needs `key` or `launch`. Any other `action` is an error.

### Files and directories

| What | Where |
|---|---|
| Configuration | `$XDG_CONFIG_HOME/lucrehulk/` (default `~/.config/lucrehulk/`) |
| Persisted state (`state.json`: active modes, leases, saved settings, pending ends) | `$XDG_STATE_HOME/lucrehulk/` (default `~/.local/state/lucrehulk/`) |
| Socket | `$XDG_RUNTIME_DIR/lucrehulk/lucrehulk.sock` (directory mode 0700) |

`XDG_RUNTIME_DIR` must be set and absolute; there is no fallback. systemd user sessions set it. The socket is the daemon's only listener: ASP.NET Core settings such as `ASPNETCORE_URLS`, `ASPNETCORE_HTTP_PORTS`, `Kestrel__Endpoints__...` or an `appsettings.json` are ignored, so no TCP port is ever opened.

A `state.json` that is not valid JSON or not a valid state is moved aside to `state.json.corrupt-<UTC time>` in the same directory, with a warning in the journal naming that file and the reason, and the daemon starts with no active modes.

## Command line

```
lucrehulk <command> [options]
```

Every command also accepts these options:

- `--wait <duration>` (for example `10s`, `2m`, `500ms`), useful right after login. For `mode start|stop|action` and `recheck` it keeps retrying for that long while the daemon socket does not accept connections. For `wake`, `sleep`, `home`, `close`, `key` and `launch` it never retries the daemon connection: with the daemon not up yet the command runs without it at once, and there `--wait` makes it wait up to that long for the adb server and the device to be online (including a serial adb does not list yet). With the daemon running, `--wait` does not wait for a configured device: the daemon answers at once when it is not online. It has no effect on `devices` and `status`. Without `--wait` a command does not wait.
- `--quiet`: hide the note printed after a run without the daemon and the progress lines for starting adb. Errors and warnings are always printed.

| Command | Does |
|---|---|
| `devices` | Lists configured devices: name, serial, connection (`Offline`, `Unauthorized`, `Online`) and the mode that owns each. Without the daemon it also lists the devices adb sees that are not configured, with `-` as the name. |
| `status` | The device table and a table of every mode with its state, lease expiry, per-device connection, whether the states are satisfied and the last error. Without the daemon the CLI cannot see which modes are active (it does not read the daemon's state); each configured mode is listed as not active. |
| `wake <device>` | Wakes the device. |
| `sleep <device>` | Puts the device to sleep. |
| `home <device>` | Wakes the device, then presses HOME. See [Home and close](#home-and-close). |
| `close <device> [<package>]` | Closes an app: `<package>`, or the app in front if none is given. Graceful by default; option `--now` force-stops it at once. See [Home and close](#home-and-close). |
| `key <device> <keycode>` | Sends an Android key code, for example `KEYCODE_HOME`. |
| `launch <device>` | Launches an app or intent. Options: `--component <COMPONENT>`, `--action <ACTION>`, `--data <URI>`, `--extra <KEY=VALUE>` (repeatable), `--force-stop`. |
| `recheck <device>` | Asks the daemon to check the device's mode states now and re-apply what is missing. Does nothing for a device that is not in an active mode. Needs the daemon. |
| `mode start <mode>` | Starts a mode. Requires exactly one of `--lease <duration>` or `--infinite`. A lease is at most 366 days. Needs the daemon. |
| `mode stop <mode>` | Ends a mode now: end actions, then restoring saved settings. Needs the daemon. |
| `mode action <mode> <action>` | Runs one of the mode's named actions on its devices that are online. The mode must be active; if none of its devices is online the command fails (exit 1) and nothing is sent. Needs the daemon. |

`wake`, `sleep`, `home`, `close`, `key` and `launch` also take `--force`: a device that belongs to an active mode refuses ad-hoc commands, and `--force` releases it from that mode first (the mode keeps running for its other devices, and the released device is no longer enforced until the mode is started again). A `setting` the mode manages stays applied on the released device: its original value is restored only when the mode is later started and stopped again with that device. Without the daemon nothing is refused and `--force` has no effect.

### Home and close

```sh
lucrehulk home phone-a
lucrehulk close phone-a                       # close the app in front
lucrehulk close phone-a com.example.simhub    # close that app
lucrehulk close phone-a com.example.simhub --now
```

`home` wakes the device first and waits up to 5 seconds for it to report awake; if it does not, the command fails and presses nothing. Then it presses HOME. It cannot get past a lock screen: on a locked device the key does nothing useful.

`close` closes the package you name, or the app in front when you name none. By default it closes the app gracefully:

1. If the app is not running, it succeeds and does nothing.
2. If the app is currently in front, it presses HOME and waits up to 2 seconds for the app to leave the foreground.
3. It asks Android to kill the app (`am kill`, which only ends apps that are in the background) and waits up to 2 seconds for it to be gone.
4. If the app is still running, it force-stops it (`am force-stop`).

With `--now` it force-stops the app straight away and does nothing else. A force-stopped app stays stopped until it is launched again, and receives no broadcasts in the meantime.

`close` refuses (exit 1, nothing is closed) when nothing is in front (a lock screen or a system window has focus), when two apps are in front (the two displays of a foldable: name the one you mean), when the target is the home app, `com.android.systemui` or `android`, and when no package is named and the home app cannot be determined (for example when no default launcher is set, so HOME resolves to the system chooser): name the package then. A named `com.android.systemui` or `android` is refused before anything is sent to the device, and is a configuration error in an `end` entry or a named action.

Every one-off device command (`wake`, `sleep`, `home`, `close`, `key`, `launch`) is also valid as a mode `end` entry or a named action, for example `end = [{ action = "close", package = "com.example.simhub" }, { action = "sleep" }]` or `{ action = "home" }`. In a request to the daemon's API, the ad-hoc action request takes the same optional `package` and `now`.

### Using lucrehulk without the daemon

`devices`, `status`, `wake`, `sleep`, `home`, `close`, `key` and `launch` work when no daemon is running. `mode start`, `mode stop`, `mode action` and `recheck` always need the daemon and fail with exit code 2 when it cannot be reached.

**Routing.** The CLI always tries the daemon first. It runs the command itself only when it could not connect to the daemon at all (the socket is missing, refuses or rejects the connection, does not accept within 2 seconds, or `XDG_RUNTIME_DIR` is not set to an absolute path), or, for `wake`/`sleep`/`home`/`close`/`key`/`launch`, when the daemon answers that it does not know the device argument and the argument is not in the CLI's configuration. A daemon that accepted the connection and then failed or timed out is an error (exit 2), never a local run, and a device or mode command is never sent again after its connection was lost (`devices` and `status` may be re-read).

**The device argument** is a configured name, a configured serial or, when there is no daemon or the daemon does not know the argument, a serial that adb lists right now. A serial that adb lists needs no configuration: with no config file at all the commands work with just adb. An argument that is none of these is an unknown device (exit 4).

**What a local run does.**

- It reads the configuration like the daemon does; an invalid configuration is exit 1 with the key paths. It is only read when the command actually runs locally, so a broken configuration does not matter while the daemon answers, except for an argument the daemon does not know (the configuration is then read to tell whether it names that argument).
- If adb is not running and `adb.start_command` is configured, it runs that command and prints `* adb server not running; starting it: ...` and `* adb server started` on standard error. A start command that does not exit within 30 seconds (one that runs the server in the foreground) delays the command by that long and prints a `warning:` line, which `--quiet` does not hide. Without a configuration there is no start command, so adb must already be running.
- A device that is not online gets no command (exit 1). With `--wait` it first waits for the adb server to answer and the device to come online.
- After a successful run, if the configuration defines any device or mode and no daemon answered, standard error gets `lucrehulk: daemon not running; ran '<command>' directly`. With no configuration there is no note. `--quiet` hides the note and the adb start lines, never an error.

**Differences from the daemon.** Without the daemon nothing is refused and `--force` has no effect. When a request is both for an unknown device and invalid, the CLI reports the invalid request (exit 1); the daemon's own API reports the unknown device. Concurrent local runs are not coordinated; there is no queue.

**Limitations.** The CLI decides that there is no daemon by whether it can reach the daemon's socket. Where it cannot while a daemon is running (a cron job, a `sudo` or ssh session with a different or unset `XDG_RUNTIME_DIR`, or a daemon that does not accept within the 2 second connect timeout), a one-off command runs locally and may touch a device that an active mode owns, because the daemon's refusal does not apply. Run the CLI as the daemon's user with the daemon's `XDG_RUNTIME_DIR`. The same physical device listed under two serials (USB and a TCP address) is not recognised as one device. Modes that were active when the daemon stopped stay active in its state and resume when it starts; a local run while it is stopped or restarting does not see them: it is not refused, and `status` shows them as not active.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. |
| 1 | Usage error, an invalid configuration (when the CLI needs to read it), a failed command (for example the device is not online, a device command failed) or any other error. |
| 2 | A command that needs the daemon (`mode ...`, `recheck`) cannot reach it, or `XDG_RUNTIME_DIR` is not set to an absolute path for it; or the daemon accepted a connection but failed, timed out or is not taking requests (it is starting up or stopping). `devices`, `status`, `wake`, `sleep`, `home`, `close`, `key` and `launch` run without the daemon instead when it cannot be reached at all. |
| 3 | Refused: the device belongs to an active mode (use `--force`), the mode conflicts with another active mode on the same device, or the mode is not active (`mode action`). |
| 4 | Unknown device, mode or action name. |

### Daemon exit codes

| Code | Meaning |
|---|---|
| 0 | Stopped cleanly (including on SIGTERM). |
| 1 | Configuration error: unreadable or malformed file, wrong value type, or invalid options, including missing or invalid fields of a state or action (the key paths are listed). |
| 2 | Environment error: `XDG_RUNTIME_DIR` unset, empty or relative; another `lucrehulkd` is running; the socket is unusable. |
| 3 | Unexpected error. |

Expected failures print `lucrehulkd: <message>` on standard error, without a stack trace.

## How the daemon behaves

**Modes and ownership.** A device belongs to at most one active mode. Starting a mode whose devices are owned by another active mode is refused (exit 3). Starting a mode applies its `keep` states to each online device, in order, stopping at the first state that does not hold afterwards; the reason is shown as the device's last error in `status`.

**Leases.** `mode start` takes a lease (`--lease 2h`) or `--infinite`. Starting a mode that is already active only replaces its lease; the last caller wins and nothing is applied again. When a finite lease expires the mode ends as if stopped. Expiry follows the wall clock: if the computer was suspended past the expiry time, the mode ends at the first check or device reconnect after resume, without re-applying any of its states first. Active modes and their leases are written to `state.json` and survive daemon restarts.

**Enforcement.** While a mode is active the daemon re-checks each online device every `check_interval`, and straight away when a device reconnects, re-applying anything that is missing. `lucrehulk recheck <device>` triggers the same check on demand. The daemon follows the adb server's device list continuously, so a device that is unplugged is marked unsatisfied and picked up again when it returns; the mode and its lease carry on meanwhile. A device is counted as gone only after it has been missing for a few seconds, which hides brief re-enumeration.

**Ending.** Ending a mode (stop or lease expiry) runs the `end` actions in order on each online device, then restores any `setting` states. A failing step is recorded and the rest still run. `reverse` and `forward` rules are not removed when a mode ends.

**Hung devices.** Each piece of mode work on one device (applying the states, ending, a named action) is abandoned after 60 seconds and recorded as that device's last error ("timed out after 60s"), and any single adb shell command is abandoned after 120 seconds. A device that stops answering therefore never stops a mode from ending, its lease from expiring or the other devices from being checked; if it was ending, its remaining end steps and setting restores are skipped for that end.

**Pending ends.** A device that is unplugged when its mode ends cannot run the end actions. With `on_return_after_end = "run_end_actions"` the daemon remembers this, and if the device returns within `return_window` it runs the mode's end actions (only those) on it. A device that returns after the window, or that has meanwhile joined another active mode, has the record dropped without anything being run. With the default `none` such a device is simply left as it is. Pending ends are persisted too.

**Resume.** On start the daemon waits up to 10 seconds for the adb server's first device list, then resumes the persisted modes: a mode whose lease has expired while the daemon was down is ended (end actions on devices that are online), the others carry on with their remaining lease and are re-checked immediately. A persisted mode that is no longer in the configuration is dropped with a warning. If the adb server is not up yet the daemon logs a warning and keeps trying in the background.

**Reconnecting to adb.** If the adb server goes away the daemon retries with a growing delay (1 second up to 30 seconds) and runs `adb.start_command` if one is configured. `adb reverse` and `adb forward` rules do not survive an adb server restart or a replug of the device; the daemon notices the missing rules on the next check or reconnect and applies them again.

**Stopping.** Stopping the daemon (SIGTERM, `systemctl --user stop`) does not end active modes, so the next start resumes them.

## Running the adb server

lucrehulk needs an adb server; there are three ways to provide one. Use one of them.

1. **External (default).** Something else keeps the server running: `adb start-server` in a login script, another tool that starts adb, or a service you wrote. With no `start_command`, the daemon only connects to `adb.host`:`adb.port` and keeps retrying.
2. **A systemd user unit.** [`examples/systemd/lucrehulk-adb.service`](examples/systemd/lucrehulk-adb.service) runs `adb nodaemon server` (optionally inside a distrobox container) and `lucrehulkd.service` is ordered after it. This recipe is optional and untested; its header lists what to verify first.
3. **`adb.start_command`.** The daemon runs the given argv itself when the server is unreachable, then waits up to 10 seconds for it to answer. For an adb in a distrobox container named `adb`:

   ```toml
   [adb]
   start_command = ["distrobox", "enter", "adb", "--", "adb", "start-server"]
   ```

   The command must start the server in the background and exit, as `adb start-server` does. A command that runs the server in the foreground (such as `adb nodaemon server` from the systemd recipe) never exits: the daemon stops waiting for it after 30 seconds, leaves it running (and does not start it a second time while it is still running), carries on once the server answers and logs a warning; use the systemd unit (option 2) for a foreground server instead. When the server still cannot be reached, the reason (command refused, not found, non-zero exit code, or no answer) is part of the "adb device tracking interrupted, retrying" warning in the journal.

   **Under systemd, prefer option 2 for an adb installed on the host.** A server started by `start_command` is a child of `lucrehulkd`, so it runs in `lucrehulkd.service`'s control group, and with systemd's default `KillMode=control-group` a `systemctl --user stop` or `restart lucrehulkd` also kills that adb server, which drops every `adb reverse`/`forward` rule (also those of other tools). Either run the server from `lucrehulk-adb.service`, or add `KillMode=process` to the `[Service]` section of `lucrehulkd.service` so only the daemon itself is stopped. An adb inside a distrobox container is probably not affected, as the server then runs in the container's own processes rather than under the unit. This is reasoned from how systemd and podman place processes, not verified.

   Any command containing `kill-server` is refused. The daemon never kills or restarts a running server. There is no mode in which lucrehulk manages the adb binary itself.

See [`docs/adb-client-requirements.md`](docs/adb-client-requirements.md) for what lucrehulk's own adb client does and why it is not built on a third-party library.

## Troubleshooting

**`The lucrehulk daemon is not running` (exit 2).** Only `mode ...` and `recheck` need the daemon; the other commands run without it (see [Using lucrehulk without the daemon](#using-lucrehulk-without-the-daemon)). Start it with `systemctl --user start lucrehulkd` and look at `journalctl --user -u lucrehulkd`. Right after login, add `--wait 10s` to the command.

**The daemon exits at once.** Exit 1 is a configuration error and the message lists the offending file or key paths (including a state or action missing a required field, such as `reverse` without `ports`); exit 2 means `XDG_RUNTIME_DIR` is unset or another daemon is already running. The unit does not restart on these.

**`XDG_RUNTIME_DIR must be set to an absolute path`.** (For `mode ...` and `recheck`; the other commands then run without the daemon, even if one is running, and such a local run is not refused by that daemon's modes: see Limitations under [Using lucrehulk without the daemon](#using-lucrehulk-without-the-daemon).) The socket lives in the runtime directory, so the CLI and the daemon must see the same one. Run both from your normal login session (or from a systemd user unit). Over `sudo`, `su` or a bare cron job the variable is usually missing; set it to `/run/user/<uid>` for that command.

**A device shows `Unauthorized`.** The phone has not accepted this computer's adb key. Unlock the phone and accept the "Allow USB debugging" prompt. `Offline` means the adb server sees the device but it is not responding; replug it. If a device never comes back until the adb server restarts, restart the server (do not use `adb reconnect`, which can leave the server unable to see the device).

**A device does not appear at all.** `adb devices -l` must list it with the same serial as in the configuration. The daemon talks to `adb.host`:`adb.port`; check that is the server you are using.

**`reverse` rules disappear.** An adb server restart or a replug removes them. This is expected; the daemon puts them back on its next check or when the device reconnects, so a rule can be missing for up to `check_interval` after a replug. Run `lucrehulk recheck <device>` to do it immediately.

**A device's last error is "the device is locked or the notification shade has focus".** The lock screen (or the notification shade) is in front, so the mode's app cannot be shown and the daemon does not try to launch it. Unlock the device, close the shade, or remove the lock screen (screen lock "None", or Smart Lock) on devices dedicated to a mode. The error clears at the next check once the app is in front; it is logged as a warning once, not at every check.

**A command is refused with "use --force".** The device is in an active mode. Stop the mode, or pass `--force` knowing it releases the device from the mode.

## Building

```sh
dotnet build Lucrehulk.slnx
dotnet test --solution Lucrehulk.slnx
```

`dotnet publish src/Lucrehulk.Daemon -c Release` and `dotnet publish src/Lucrehulk.Cli -c Release` produce self-contained, ReadyToRun, `linux-x64` output. This is set in the two project files and applies only while publishing; there is no trimming and no Native AOT. The output folder is `src/<project>/bin/Release/net10.0/linux-x64/publish/` unless you pass `-o`.

Published sizes (Release, ReadyToRun, self-contained): `lucrehulk` about 88 MB and `lucrehulkd` about 108 MB per folder, most of it the .NET runtime (the daemon also carries ASP.NET Core).

Startup time of `lucrehulk --help` from the published build, wall time over 10 runs on the development machine: minimum 118 ms, median 121 ms, maximum 133 ms.

### Verify on the rig

On 2026-12-23 these facts that `close` and `home` rely on were checked on one device, a Motorola Edge 50 Neo running Android 16 with a default launcher set: the output and exit codes of `pidof`, the output of the HOME `resolve-activity` command below, that `am kill` ends an app in the background but not the app in front, that `am force-stop` ends an app and succeeds silently when it is not running, that the lock screen's focused window is `NotificationShade` and HOME does nothing there, and that HOME does not wake a sleeping device. None of this was checked on another device model, another Android version or a foldable. Before relying on `close` or `home` on such a device, run these against it (replace `<package>` with an app you can start and stop):

- `adb shell pidof <package>`: prints the process ids and exits 0 while the app runs, and exits 1 with no output when it does not. `close` uses this to tell whether the app is running.
- `adb shell cmd package resolve-activity --brief -c android.intent.category.HOME -a android.intent.action.MAIN`: the last line should be `package/.Activity` of your launcher. `close` uses it to refuse to close the home app.
- Put an app in the background (open it, then press HOME), run `adb shell am kill <package>`, then `adb shell pidof <package>`: it should now exit 1. If the app is still running, the graceful close falls back to a force-stop on that device.
- With the app in front, run `adb shell am kill <package>` and then `pidof` again: the app should still be running, because `am kill` does not end the foreground app.
- On a foldable, open an app on each display and run `adb shell dumpsys window | grep mCurrentFocus`: it should list a focused window on each display. `close` without a package refuses in that case and asks you to name one.
- On a foldable with an app open on each display, run `adb shell input keyevent KEYCODE_HOME` and note which display goes to the home screen. `home` and the graceful `close` press HOME without naming a display, so if HOME acts on one display only, a graceful close of an app on the other display cannot send it to the background and ends with a force-stop.
- On a device with no default launcher set (more than one launcher installed and none chosen as the default), run the `resolve-activity` command above: it may print `android/com.android.internal.app.ResolverActivity`, the system chooser. lucrehulk then cannot tell which app is the home app and refuses `close` without a package.
- For each app you close, check that `adb shell pidof <package>` prints its process ids while it runs. For an app whose process is not named after its package, `pidof` prints nothing even while it runs (look for its processes in `adb shell ps -A`), so a graceful close of it finds nothing running, does nothing and reports success; `--now` force-stops it regardless.

## Optional: udev rule

[`examples/udev/99-lucrehulk.rules`](examples/udev/99-lucrehulk.rules) shows how to run `lucrehulk recheck` when a device is plugged or unplugged, as an alternative to waiting for `check_interval`. It is untested, runs as root outside your session and needs care to reach your socket; polling is the default and enough for most setups.

## More

- [`examples/`](examples/): sample configuration, systemd units, udev rule.
- [`docs/adb-client-requirements.md`](docs/adb-client-requirements.md): the adb server protocol client.
