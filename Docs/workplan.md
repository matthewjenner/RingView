# RingView - Work plan

The living build tracker: what phase we are in, what's done, what's next, and
the decisions log. Newest decisions go at the top of the log.

## Current effort: rewrite in .NET 10 + Avalonia (v0.2.0, cutover)

The Electron app (v0.1.8, shipped) works but is heavy (~500 MB installed, a
Chromium + Node runtime per launch). The rewrite moves RingView to the same
stack and standards as the author's other desktop apps (Klakr for the installed
desktop app shape, Updatr for the newest conventions): .NET 10, Avalonia 12,
CommunityToolkit.Mvvm, xUnit v3 + AwesomeAssertions, Velopack for installer
and updates, releases on this repo.

Done means: every row in [PARITY.md](PARITY.md) is verified in the Avalonia
app, the golden fixtures pass against the C# code, and v0.2.0 is released.

### Phases

| Phase | Scope                                                                                                                                    | Status      |
| ----- | ---------------------------------------------------------------------------------------------------------------------------------------- | ----------- |
| M0    | Docs and repo prep for going public: scrub personal details, MIT license, not-affiliated notice, parity checklist                        | Done        |
| M1    | Golden capture in the TypeScript app: characterization tests that export JSON fixtures; scrubbed Ring protocol recordings                | Done        |
| M2    | Spikes: C# Ring sign-in/token/snapshot + live view held past 10 min; Avalonia 12 video tiles with overlays and audio, CPU measured       | Done        |
| M3    | .NET scaffold (Klakr layout, Updatr standards), Core ported against the goldens                                                          | Done        |
| M4    | Ring client (REST, auth, token rotation, signaling, WebRTC session) with protocol tests                                                  | Done        |
| M5    | Streaming and snapshots: keep-alive, stagger, Go-Live, snapshot loop, decode + render, audio                                             | Done        |
| M6    | UI to parity: sign-in, wall, tiles, popovers, settings, tray, theme                                                                      | Done        |
| M7    | Desktop and release: single instance, autostart, Electron data import, Velopack, release workflow, soak test                             | Done        |
| M8    | Cutover: uninstall Electron, install v0.2.0, make the repo public, retire `RingView-releases` + the `GH_TOKEN` secret, remove the TS app | In progress |

### Golden tests

Characterization ("golden master") tests pinned the Electron app's behavior so
the C# code could be checked against it: vitest tests over the TypeScript wrote
their expected results to JSON fixtures, and xUnit tests replay the same
fixtures. Since cutover the generator is gone (it is in git history) and the
fixtures are frozen: they are the C# app's regression spec. Coverage:

- Pure logic: settings defaults and normalization, layout columns, formatting,
  redaction, Ring error classification.
- Timelines with fake clocks: the per-camera keep-alive loop (scheduled swap,
  unexpected end, failed open, stop during retry), the controller (stagger,
  Go-Live auto-stop only for Snapshot cams, interaction reset, revert to
  snapshots on stop, hidden/offline cams, one-shot re-auth), and the snapshot
  loop (no overlap, timeout, keep last frame).
- Ring wire protocol: REST and signaling messages recorded from a real
  session through `ring-client-api`, scrubbed of every identifier, token,
  address, and name before anyone reads them.

Every fixture still describes the app's behavior, so all of them stay. To
change behavior on purpose, change the C# test's expected trace and list the
change under "Known Electron quirks"; don't hand-edit a fixture.

| Fixture                | Pins                                                                            |
| ---------------------- | ------------------------------------------------------------------------------- |
| `settings-defaults`    | First-run settings for wired and battery cams                                   |
| `settings-normalize`   | Snapping to allowed intervals/auto-stops (ties go low), battery floor           |
| `settings-file-load`   | How `settings.json` shapes (missing, corrupt, partial) load                     |
| `layout-columns`       | Columns per preset and camera count                                             |
| `format`               | Duration, bytes, age, interval and auto-stop labels                             |
| `redact`               | Redaction of registered secrets and token/password/Bearer/JWT shapes            |
| `ring-error-kind`      | Error message/code -> invalid-token / rate-limited / network / unknown          |
| `keepalive-timelines`  | One camera's keep-alive loop: swaps, early ends, retries, stops                 |
| `snapshot-timelines`   | Snapshot loop: cadence, overlap, timeout, keep-last-frame, honest age           |
| `controller-timelines` | Modes, stagger, Go-Live/auto-stop, settings, sign-out, token rejection          |
| `ring-protocol`        | A real recorded session, scrubbed: REST shapes, signaling order, SDP, RTP facts |

### Recording the Ring protocol fixture

(History: the recorder was Electron-era tooling, removed at cutover and in git
history. A new recording would need a C# recorder with the same leak check.)
`./scripts/ring-protocol/run.sh <scratch-dir-outside-repo>` (installed RingView
closed) piped the Electron app's stored token into `record.ts`, which drives
the real `ring-client-api` for about a minute (device list, one snapshot of a
wired cam, ~25s of live view; never a battery cam) and pipes the rotated token
straight back into the store. `scrub.ts` then writes
`Tests/Golden/ring-protocol.json` only if its leak check passes: every raw
string that is not a literal in the public `ring-client-api`/`werift` sources,
and every raw number of 5+ digits, must be absent from the output (failures are
reported by JSON path only). The raw capture is deleted. Model names and device
kinds are scrubbed too; they would publish the owner's camera inventory.

What the recording taught the port (see the fixture for detail):

- Startup is: OAuth refresh (rotates `rt`), `devices/v1/locations`,
  `clients_api/ring_devices`; then `ring-client-api` subscribes every camera to
  ding/motion events and PATCHes `clients_api/device`. RingView needs none of
  the subscriptions or push registration.
- Snapshot: `app-snaps.ring.com/snapshots/next/<id>?after-ms=<ms>&extras=force`;
  the honest age comes from the `date` vs `x-time-millis` response headers.
- Live: `clap/ticket/request/signalsocket` -> signaling WebSocket ->
  `live_view` (offer) + trickled `ice` -> `session_created`, `sdp` (answer) ->
  `activate_session` + `stream_options` -> `notification camera_connected`,
  `camera_started`, `stream_info` -> `ping`/`pong` every 5s -> `close`.
- Media: H.264 payload type 98 (SPS, PPS, SEI as single NAL units, IDR and
  slices as FU-A), Opus payload type 96 in 60 ms packets. Ring answered the
  unbundled `ring-client-api` offer with separate transports and host
  candidates on UDP and TCP; Ring reports `transcoding: true`.

### Known Electron quirks the rewrite fixes on purpose

The goldens record behavior as it is. Where it is a bug, the C# tests assert
the fix instead and this list says why:

- **A session opened after a stop was left running.** If the keep-alive was
  stopped while Ring was still answering, the Electron app kept the new
  session (and its swap timer) until Ring's cutoff. The rewrite closes it at
  once (`ControllerTests.StoppingWhileASessionOpensClosesThatSession`).
- **Staggered live starts survive sign-out.** Pending 8s-staggered starts were
  not canceled and then failed against the closed session; the rewrite cancels
  them (`ControllerTests.SignOutCancelsStaggeredStartsThatHaveNotHappenedYet`).
- **Snapshot loops survive sign-out and forced re-auth.** `logout()` and the
  invalid-token path stop live streams but not snapshot loops, which keep
  ticking and fail with "Not connected to Ring" every interval
  (`controller-timelines`, the sign-out and rejected-token scenarios). The
  rewrite stops all snapshot loops in both paths.

### Spike results (M2)

- **2026-11-05 - C# live view works.** `Spikes/RingView.Spike` (SIPSorcery
  10.0.17, bundled offer) got a full Ring live view: ICE connected in 0.2s,
  first audio and video RTP at 1.5s, 60s run = 1,422 frames (~24 fps), 29
  keyframes, ~1.4 Mbps; the H.264 capture decodes cleanly with ffmpeg
  (1920x1080, zero errors). Ring accepts a BUNDLE offer, so SIPSorcery's
  default (single transport) is fine; no unbundled transport needed.
- **2026-11-05 - Keep-alive soak passed.** `soak` ran back-to-back sessions
  replaced every 8.5 min for 11 min total: session 1 held ~24 fps with audio
  for the full 510s (well past the ~70s `activate_session` limit), and the
  swap to session 2 showed its first frame about 1s after session 1 stopped
  (new ticket, socket, offer). No unexpected ends.
- **2026-11-05 - Video tiles and audio work in Avalonia 12.**
  `Spikes/RingView.VideoSpike` shows live Ring video in Avalonia tiles styled
  like the Electron ones, with overlays (badge, button) drawn over the video:
  no airspace problem, because frames go into a `WriteableBitmap`, not a native
  child window. Audio: Opus RTP payloads decoded with Concentus (already a
  SIPSorcery dependency) and played through NAudio 3.3's `WasapiPlayer`, 60 ms
  packets, 50-180 ms buffered, no underruns.
- **2026-11-05 - Decode path chosen by measurement** (same machine, wired 1080p
  cams at ~24 fps, 90-120s runs, CPU as a share of one core):

  | Path                                                 | 3 cams | 4 tiles + audio | RAM        |
  | ---------------------------------------------------- | ------ | --------------- | ---------- |
  | Electron v0.1.8 (Chromium GPU decode, ffmpeg remux)  | 24%    | n/a             | 905 MB     |
  | Media Foundation software decode + CPU NV12->BGRA    | n/a    | 144%            | 310 MB     |
  | Media Foundation DXVA + GPU convert/scale, sync read | 44%    | 52%             | 330 MB     |
  | Same, pipelined readback (one frame, ~40 ms, of lag) | 31%    | 37%             | 300-360 MB |
  | Transport only (SIPSorcery, no decode)               | 4%     | n/a             | 207 MB     |

  Zero frames dropped in every run. The rewrite uses the last row: Windows'
  own H.264 decoder on a D3D11 device, the D3D11 video processor converting and
  scaling to tile size on the GPU, and a pipelined readback of the small BGRA
  picture. **No FFmpeg ships at all** (Electron shipped ~80 MB of it); the
  software decoder is the fallback when no hardware decoder is available. CPU
  is within ~1.3x of Electron at a third of the memory. Further headroom if
  needed (M5): one shared D3D11 device instead of one per tile; Avalonia GPU
  interop to show the decoder's texture directly (no readback or upload); stop
  decoding tiles hidden by solo mode; decode audio only for unmuted tiles.

- **2026-11-05 - Token import works.** The spike decrypts the Electron app's
  `credentials.bin` and writes rotated tokens back in the same format; the
  token carries `rt`, `hid`, and `pnc` (push credentials), and every field is
  preserved on rotation.

### Core port (M3)

- **2026-11-05 - Scaffold and Core done.** `RingView.slnx`, `global.json`
  (SDK 10.0.403, Microsoft.Testing.Platform), Updatr-style
  `Directory.Build.props` / `Directory.Packages.props`, `Src/RingView.Core`
  and `Tests/RingView.Core.Tests` (xUnit v3 + AwesomeAssertions +
  FakeTimeProvider), ASCII / US English / Core-purity convention tests, and a
  `dotnet` CI job. All 10 behavior fixtures except `ring-protocol` (that one is
  for M4) replay green; mutation checks (8 min instead of 8.5 min keep-alive;
  arming auto-stop for Live cams; leaving snapshot loops on at sign-out) each
  fail the replay at the expected scenario.
- **Single-threaded core.** The controller and state machines run on one
  `CoreLoop` thread with an injected `TimeProvider`, mirroring the Electron
  main process. That keeps them lock-free and lets the tests replay the
  recorded timelines deterministically (1 ms steps, loop pumped between steps).
- **Controller traces are compared per millisecond.** Keep-alive and snapshot
  traces match entry by entry; controller traces match as the same set of
  events in each millisecond, in the same millisecond order. The order inside
  one millisecond in the recording is how many promise hops each JavaScript
  chain took, which is not app behavior.
- **settings.json keeps the Electron format** (`version: 1`), so importing the
  Electron settings is a plain read (`SettingsDocument.Parse`).
- **Convention scope during the rewrite.** The ASCII / US English tests walk
  everything except the Electron `electron/` tree and npm tooling; Ring's host
  `api.prod.signalling.ring.devices.a2z.com` is the one allowed vendor
  spelling. The `.NET` version stays `0.0.0` (never releases) until parity.

### Ring client (M4)

- **2026-11-06 - `Src/RingView.Ring` done and proven live.** The C# port of
  the ring-client-api subset: OAuth refresh and password + 2FA sign-in
  (`RingOAuth`, `RingSignIn`), the wrapped token (`RingToken`, every field kept
  on rotation), authenticated REST with early access-token refresh, a single
  401 retry and session re-creation on Ring's "hardware_id not found" 404
  (`RingRestClient`), devices with ring-client-api's battery/offline rules
  (`RingDevices`), snapshots with the 10 s / 10 min (battery) cache and Ring's
  honest age (`RingSnapshots`), and live view (`LiveCall` signaling,
  `SipSorceryPeer`, `SignalingSocket`, `RingLiveSession`). 20 tests, most
  replaying `ring-protocol.json`: the refresh request shape, every recorded
  device's facts and order, the snapshot request, and the full signaling
  sequence (message order and body fields). Mutation checks (no
  `activate_session`; no "health without battery" rule) fail them.
- **2026-11-06 - Production smoke test passed.** `Spikes/RingView.Spike smoke
5 120` ran `WallController` + `RingConnector` against the real service for 5
  minutes with a 2-minute keep-alive: 3 live cameras at ~24 fps with audio,
  2 staggered swaps each, 0 early ends; the battery camera got its startup
  snapshot and then the cached frame (10-minute battery lifetime); token
  rotations were persisted to the Electron store, which stayed signed in.
- **Re-recorded the protocol fixture** after finding the scrubber dropped
  whether a device has a `health` object (ring-client-api treats "health but
  no battery fields" as no battery) and replaced numeric-string battery levels.
  Both are now kept; the leak check still passes.
- **Retries live in Core, not the REST layer.** ring-client-api retried
  network failures forever every 5 s inside each request; here a request fails
  after 20 s and the keep-alive (3 s retry) and snapshot loop (next tick)
  decide what happens next.
- **Threading.** The Ring layer uses `ConfigureAwait(false)` throughout and
  posts its events (token rotation, session end, byte counts batched) to the
  synchronization context the connection was created on, i.e. the
  `CoreLoop`. Media goes straight to the app's `ILiveMediaRouter` on network
  threads.
- **Identity.** A fresh sign-in gets a new random hardware id, stored inside
  the token (as ring-client-api does); an imported Electron token keeps its id,
  so Ring sees the same client. A re-created session reports `device_model:
RingView`. Push-notification registration is not ported (unused).
- **Notices.** `THIRD-PARTY-NOTICES.md` carries ring-client-api's MIT notice
  (required for the port) and points to SIPSorcery's license.

### Media (M5)

- **2026-11-06 - `Src/RingView.Media` done and proven live.** The spike's media
  path as production code: `VideoPipeline` (one per camera, decoder thread,
  resizable output, hardware decoder with software fallback at start or on
  failure), `HardwareH264Decoder` (DXVA + D3D11 video processor + pipelined
  readback), `SoftwareH264Decoder`, `AudioMixer` (every unmuted camera mixed
  into one WASAPI output) and `MediaRouter` (Ring's live media to pipelines and
  the mixer). 11 tests: both decoders on a synthetic 1080p clip
  (`Tests/Fixtures/testsrc-1080p.h264`, an ffmpeg test pattern, so no real
  footage is committed; the hardware test skips where there is no GPU decoder,
  such as CI), hardware vs software picture agreement, fallback, keyframe skip,
  resize, Opus/PCMU decode, mute and volume.
- **2026-11-06 - Production media smoke passed.** `smoke 3 120 --decode` (3
  live cameras, a keep-alive swap each): every received frame decoded on the
  hardware path, none dropped, **19% of one core and ~220 MB** for the whole
  stack without UI rendering (Electron: 24% and 905 MB with rendering). With
  `--audio`, every packet of the unmuted camera was decoded and played; muted
  cameras decoded none.
- **Behind on video means skip to the next keyframe**, not drop the oldest
  picture. Found live: a camera dropped frames once while its decoder started,
  and dropping single H.264 pictures smears the image until the next keyframe
  (up to 4 s, the PLI interval). Now the queue clears and nothing is decoded
  until an IDR picture arrives, so the tile freezes briefly instead.
- **One audio output, not one per camera.** Unmuted cameras are mixed (NAudio
  `MixingSampleProvider`) into a single WASAPI stream opened on first unmute.
  Muted cameras are not decoded at all. Ring normally answers with Opus; PCMU
  is supported in case it does not, so the codec now travels with each payload
  (`AudioCodec`, from the RTP payload type).
- **The media router contract lives in Core** (`ILiveMediaRouter`), so Media
  does not depend on the Ring library or SIPSorcery.
- **Video spike removed** (replaced by `Src/RingView.Media`; its measurements
  are above, its code is in git history).

### UI (M6)

- **2026-11-06 - The Avalonia app runs, in demo mode and against the real
  account.** `Src/RingView.App` (views + view models, CommunityToolkit.Mvvm)
  and `Src/RingView.Platform` (DPAPI token vault, atomic settings file, log
  file, Electron import). Tile states come from `Core.Presentation.TileDisplay`,
  a pure port of the Electron tile's rules with one test per branch. The real
  run imported the Electron token and settings, connected, rotated the token,
  and drew the live wall at **25% of one core and ~350 MB** with the UI
  rendering (Electron: 24% and 905 MB). See [PARITY.md](PARITY.md) for what is
  verified and what is only implemented so far.
- **Demo mode and screenshots.** `--demo` runs the real controller and media
  pipeline against synthetic cameras (the test-pattern clip, a generated
  snapshot, one offline, one failing, one hidden) with in-memory storage;
  `--demo-signin` starts at sign-in; `--screenshot <folder>` saves the main
  screens as PNGs and exits. That is how the look is reviewed: no real footage
  is ever captured or committed.
- **Data lives in `%APPDATA%\RingView\App\`** (settings.json, token.dat,
  logs), one level below the Electron app's files, so the two never overwrite
  each other. settings.json keeps the Electron format.
- **Until cutover the token is mirrored to the Electron app**
  (`ElectronMirrorVault`): Ring rotates the refresh token on use, so the new
  app writes every rotation back into the Electron store as well, or the
  installed Electron app would be signed out by a stale token. Do not run both
  at once. Removed at cutover (M8).
- **Light theme fix:** stage placeholder text is always light (the stage is
  black in both themes; Electron's dark-on-black text vanished). Listed in
  PARITY.md under deliberate differences.
- **2026-11-06 - Headless UI tests.** `Tests/RingView.App.Tests` (11 tests)
  run the real window and views on Avalonia's headless platform with Skia,
  drive them with simulated mouse and keyboard against the demo cameras, and
  check the effect in the view models and the saved settings: drag-to-reorder
  (and a plain click not reordering), solo + Esc, the hidden panel, the gear
  menu changing a mode, the stats popover, F11, settings, sign-out, and
  sign-in through 2FA to the wall. `Avalonia.Headless.XUnit` is not used: it is
  built against xunit.v3 3.x and fails discovery on xunit.v3 4
  (`MissingMethodException`), so `UiHarness` runs a `HeadlessUnitTestSession`
  directly from plain `[Fact]`s.
- **Found by the UI tests: a shutdown crash.** A timer or network callback that
  posted to the `CoreLoop` after it was disposed threw
  `ObjectDisposedException` on a pool thread and killed the process. A closed
  loop now drops late work (and `Send` stops waiting for it); `CoreLoopTests`
  pins it.
- **M6 remainder:** the tray and close-to-tray (App-level, not reachable from
  headless tests) and the rows still `[~]` in PARITY.md get a manual pass with
  the M7 build.

### Desktop and release (M7)

- **2026-11-06 - Single instance, Start with Windows, updates, release
  workflow.**
  - `Platform.SingleInstance` (the Klakr pattern): a session-local mutex, and
    a named pipe the second launch uses to ask the running one to show its
    window. Two copies would rotate the same Ring token. Debug builds use
    other names, so a dev build can run next to the installed app (but not
    against the same account: see "Do not run both" above). Demo runs skip
    it.
  - `Platform.AutoStart`: "Start RingView when I log in" is a value under
    `HKCU\...\CurrentVersion\Run` pointing at the running exe. It is applied
    on every settings load and change, so an update that moves the exe
    re-points it. It is applied only when Velopack reports an installed copy
    (Electron likewise skipped it unpackaged), and it is removed by the
    uninstall hook.
  - `Core.Updates.UpdateService`: the Electron UpdateService's states over an
    `IUpdater` seam. It checks 5 s after launch and then hourly, downloads in
    the background, and installs on quit (Velopack `WaitExitThenApplyUpdates`).
    The banner or tray can restart into the update sooner. It runs on the core
    loop and is tested with fake time (`UpdateServiceTests`). The banner text
    is `Core.Presentation.UpdateBanner`. `Platform.VelopackUpdater` reads this
    repo's GitHub releases without a token.
  - `.github/workflows/release-dotnet.yml` (Klakr's release workflow) reads
    `VersionPrefix`, tests, publishes win-x64 self-contained, runs
    `vpk pack`, and creates the release in this repo. It is idempotent on the
    version and skips 0.0.0, so nothing ships before cutover. It fails rather
    than publish while the repo is private, because installed copies could not
    read that release. The Electron `release.yml` keeps shipping v0.1.x until
    cutover.
  - Scripts:
    - `scripts/dotnet-bump-version.sh` edits `Directory.Build.props`.
    - `scripts/dotnet-run.sh` cleans, builds and runs.
    - `scripts/dotnet-pack.sh` builds the installer locally into
      `artifacts/`.

    They are renamed to Klakr's `Scripts/` names when the Electron scripts go
    at cutover.

  - Verified locally:
    - `dotnet-pack.sh` produced `RingView-win-Setup.exe` (71 MB; the
      self-contained publish folder is 245 MB).
    - The published exe ran uninstalled (`--demo-signin --screenshot`).
    - The license files ship with it: `LICENSE.txt`,
      `THIRD-PARTY-NOTICES.md`, and `licenses/` for SIPSorcery and Concentus.

- **M7 remainder:**
  - Install the local Setup.exe once, to check the install, the Start with
    Windows entry, the second-launch focus, and the uninstall cleanup.
  - The M6 manual pass on the tray.
  - A soak run of the full app.
  - An update end to end needs a real published release, so it is first
    exercised by 0.2.0 -> 0.2.1 after cutover.

### Cutover (M8)

- **2026-11-10 - v0.2.0 released from this repo.** The repo went public, the
  version moved to 0.2.0, and `release-dotnet.yml` built and published the
  Velopack release. The Electron release workflow (`release.yml`) was removed at
  the same time, since its releases repo is being deleted. The M6/M7 manual
  checks (install, Start with Windows, second-launch focus, tray, close-to-tray,
  the `[~]` rows in PARITY.md) and the soak run move here and are done on the
  installed v0.2.0 rather than a pre-release build: one user, and a broken
  release is fixed by reinstalling the next one.
- **2026-11-10 - Installed.** The Electron app was uninstalled and the
  `RingView-releases` repo deleted. v0.2.0 installed, imported nothing new (the
  token and settings were already in `%APPDATA%\RingView\App`), connected and
  rotated its token.
- **2026-11-12 - Electron removed.** Deleted `electron/`, the npm/TypeScript
  tooling (package.json, Vite, ESLint, Prettier, husky), the Electron icons and
  scripts, the protocol recorder, `ElectronMirrorVault` and the spikes.
  - The spike's `smoke` command became `Tools/RingView.Smoke` (in the solution,
    so CI builds it). It uses the installed app's vault instead of Electron's.
  - The scripts moved to Klakr's names: `Scripts/run.sh`, `pack.sh`,
    `bump-version.sh`, `gen-icons.sh` (now writing the app's Assets).
    `release-dotnet.yml` became `release.yml`.
  - The pre-commit hook is plain git (`.githooks/pre-commit`, gitleaks only;
    enable with `git config core.hooksPath .githooks`). CI keeps the full-history
    gitleaks scan and runs the .NET tests.
  - `ElectronImport` stays for a release or two in case of a reinstall.
- **To do:**
  - The manual checks on the installed app (Start with Windows, second-launch
    focus, tray, close-to-tray, the `[~]` rows in PARITY.md) and a soak run.
  - Delete the unused `GH_TOKEN` secret (and revoke its token).
  - Ship 0.2.1 to prove an update end to end.

### VPN packet loss (0.2.1)

- **2026-11-29 - Smeared, unusable video over a VPN, found and fixed.** The
  Electron app had it too. Measured with new per-session receive stats
  (`RtpVideoStats`, printed by `Tools/RingView.Smoke` and logged by the app):
  - Over ExpressVPN (Lightway, tunnel MTU 1350), every session lost 48-84% of
    its video packets. The largest payload received was 1300 bytes; none were
    late or duplicated. Ring sends full-size packets with ~1388-byte payloads
    (~1440 bytes on the wire), so the tunnel dropped exactly those. Windows
    never reassembled a fragment, so they were dropped, not fragmented. Resends
    (NACK) could not help: they are the same size.
  - ExpressVPN split tunneling (Bypass VPN for RingView.exe) installed its
    filter but had no effect: SIPSorcery's default dual-stack `::` sockets were
    not redirected.
  - With IPv4 sockets (`X_BindAddress = IPAddress.Any`) and the bypass rule, 15
    sessions over two runs with the VPN connected lost 0 packets and received
    full-size payloads. A/B with dual-stack sockets under the same rule: loss
    returned in every session opened while the VPN was up.
  - Fix for users: IPv4 sockets in the app (0.2.1), plus the VPN's per-app
    bypass for RingView. Everything else stays in the tunnel.
- Done in 0.2.3: a damaged stream shows a red error, never a damaged or stale
  picture (below).

### Battery freshness and package refresh (0.2.2)

- **2026-12-06 - The battery % could be a day old.** It was read once per
  connection (at launch) and never again. Measured with
  `Tools/RingView.Smoke battery` / `battery-watch`:
  - Ring's device list carries the camera's last report time
    (`health.last_update_time`, Unix seconds), equal to the health endpoint's
    `updated_at`; both gave the same level, so no extra request is needed.
  - Reports came minutes to tens of minutes apart. Two minutes of live view did
    not produce one. The report time can be slightly ahead of this PC's clock.
  - Fix: reload the camera list every minute while connected (cloud data, does
    not wake the camera; homebridge-ring polls every 20 s by default). The pill
    turns orange at 30 min without a report and red at 2 h. Each change of
    level or report time is logged, to tune the thresholds from real cadence.
- **2026-12-06 - Packages refreshed**, staying on .NET 10 (LTS): Microsoft.* and
  System.* packages track 10.x, not the 11.x STS line. SIPSorcery 10.0.17 ->
  10.0.21 includes the fix for GHSA-mc26-5x96-8x52 (DTLS handshakes could block
  thread-pool workers) plus ICE/BUNDLE changes, so it gets a live smoke test
  before release. Avalonia 12.2.1, Concentus 2.2.3, xunit.v3 4.0.4,
  ProtectedData 10.0.15, TimeProvider.Testing 10.11.1. NAudio stays 3.3.0
  (22.0.0 is the mis-numbered old build); Velopack 1.2.161 is current.

### Damaged video shows an error, not a picture (0.2.3)

- **2026-12-06 - A lossy path no longer smears the picture.** SIPSorcery's frame
  assembly passed incomplete frames to the decoder, and every picture after a
  loss built on the damage. RingView now assembles H.264 itself
  (`H264FrameAssembler`, RFC 6184 single NAL / STAP-A / FU-A): a frame is passed
  on only if every packet from the previous frame's end to its marker arrived
  and its fragments join up (a marker that overtakes earlier packets waits for
  them). From the first incomplete frame, nothing is decoded until a complete
  keyframe; a keyframe is requested at once (at most every 0.5 s, plus the
  usual 4 s PLI). The session reports the damage (`ILiveSessionSink.
  OnVideoDamaged`), and the tile shows a red "Video lost in transit" stage with
  no picture: the owner's rule is an error, never a stale or broken image.
  - Live over the VPN without the bypass (48% loss, nothing above 1300 bytes):
    every camera DAMAGED throughout, ~1400 frames withheld per minute, 0 decoded,
    sessions and audio unaffected. No complete keyframe can cross that tunnel.
  - Live on a clean path: 0 frames withheld, every frame decoded in hardware.
    The decoder's one-off catch-up drop at session start is gone too: frames are
    passed on from the first keyframe.
  - Demo: `DemoRing.SimulateDamage` drives the stage for screenshots and the UI
    test.

### .NET runtime patch (0.2.4)

- **2026-12-06 - SDK 10.0.404 (runtime 10.0.15).** `global.json` pins the SDK,
  and the self-contained release bundles that SDK's runtime, so a runtime
  security patch reaches users only through a pin bump and a release. 0.2.3 was
  built on 10.0.403 (runtime 10.0.14); 10.0.15 fixes 16 CVEs. Verified: a
  publish with the new pin carries System.Private.CoreLib 10.0.15. Stay on the
  LTS line (10.0.x) and move the pin with each servicing release.

### .NET LTS lock

- **2026-12-06 - `global.json` locks the major, not an SDK build.** It now reads
  `10.0.100` with `rollForward: latestFeature` and `allowPrerelease: false`:
  any GA .NET 10 SDK, never 11. CI's `setup-dotnet` (v6) turns `latestFeature`
  into channel `10.0`, so each release builds on the newest 10.0 SDK and bundles
  its runtime without a manual pin bump (supersedes the 0.2.4 pin above).
  Windows projects target `net10.0-windows10.0.26100.0`, the newest Windows SDK
  the .NET 10 SDK supports; the minimum OS stays 10.0.19041.0
  (`SupportedOSPlatformVersion`). Packages unchanged: all were already latest
  stable, and ProtectedData / TimeProvider.Testing stay on 10.x (11.x is STS).

### Decisions log

- **2026-11-10** - Ship v0.2.0 before removing the Electron sources: the
  remaining parity checks are manual and are done on the installed release.
  Electron is not coming back, so its release workflow went first and the
  `RingView-releases` repo is to be deleted.

- **2026-11-05** - Rewrite in .NET 10 + Avalonia 12 on `main` (single dev,
  single user, no Electron releases needed meanwhile). Electron stays the
  shipping app until parity; its code is removed at cutover. Version 0.2.0.
- **2026-11-05** - Ring integration is a C# port of the subset of the
  MIT-licensed `ring-client-api` we use (OAuth + 2FA, token format `{rt, hid}`
  base64, device list, snapshots, the signaling WebSocket), with WebRTC from
  SIPSorcery. No Node sidecar: if the live-view spike cannot be made to work,
  the rewrite stops and the Electron app stays. SIPSorcery is BSD-3 with an
  added geographic use restriction; acceptable for this project.
- **2026-11-05** - Live audio is required. It may land as a fast follow after
  video inside the rewrite, but v0.2.0 is not done without it.
- **2026-11-05** - Velopack installer and updater with releases on this repo,
  which therefore goes public (the in-app update check reads public GitHub
  releases without a token). The separate `RingView-releases` repo is retired.
  A fresh install replaces the Electron install; no installer-to-installer
  migration (one user).
- **2026-11-05** - One-time import of the Electron app's data: the refresh
  token (Chromium `v10` format: AES-256-GCM, key DPAPI-protected in
  `Local State`) and `settings.json` (camera modes, hidden cams, layout, app
  settings).
- **2026-11-05** - Media stack: SIPSorcery (WebRTC), Windows Media Foundation
  H.264 decoder with D3D11/DXVA via Vortice.MediaFoundation +
  Vortice.Direct3D11 (MIT), Concentus (Opus) and NAudio 3.3 (WASAPI). Chosen
  over FFmpeg (LGPL binaries to ship) and LibVLC (native child window, so no
  overlays over video). Use the NAudio 3.x family: `NAudio.Wasapi` 22.0.0 on
  nuget.org is a mis-numbered old build that depends on NAudio.Core 2.2.
- **2026-11-05** - Tests: xUnit v3 on Microsoft.Testing.Platform +
  AwesomeAssertions (the Apache-2.0 fork of FluentAssertions 7, as in Updatr;
  FluentAssertions 8 is commercially licensed).
- **2026-11-05** - Repo prep: history scanned with gitleaks (default rules, no
  allowlist): only the redactor's deliberate fake fixtures match. Actions logs
  scanned clean. Personal setup details removed from the docs; MIT license and
  a not-affiliated-with-Ring notice added. `KICKOFF.md` (the original Electron
  spec) retired; its decisions are summarized below and it remains in git
  history.

## Electron era (v0.1.x) - summary

Built in phases, each verified live before the next:

| Phase | Scope                                                                                                                          |
| ----- | ------------------------------------------------------------------------------------------------------------------------------ |
| 0     | Security baseline + electron-vite scaffold (gitleaks pre-commit + CI, `safeStorage` TokenStore with atomic rotation, redactor) |
| 1     | Ring spike: one camera's Live View held past 10 min with the keep-alive (13:39 uptime, 2 sessions, 0 unexpected ends)          |
| 2     | Token lifecycle: rotation persistence, startup validation, invalid-token / 90-day cap -> forced re-auth                        |
| 3     | Multi-camera grid, per-camera players, staggered keep-alive                                                                    |
| 4     | Live/Snapshot modes, smart defaults, Go-Live + auto-stop, hide cameras, offline/error tiles, telemetry                         |
| 5     | Layout presets, drag-reorder, solo/fullscreen, theme                                                                           |
| 6     | Tray + close-to-tray, auto-start, single instance, settings, About                                                             |
| 7     | NSIS installer, electron-updater, idempotent release workflow                                                                  |

Original choices (from the retired kickoff spec): Electron because Ring's only
mature client library is Node; video as MPEG-TS over a loopback WebSocket into
`mpegts.js`; installers published to a separate public repo so the source
could stay private.

Fixes and decisions that shaped behavior (all carried into the rewrite's
goldens or parity list):

- Releases must be non-draft, pre-created by the workflow (avoids duplicate
  releases), and idempotent on version.
- `asar: false` plus an after-pack hook, because a transitive dependency
  resolves files from an internal `node_modules`. Electron-only; goes away.
- Snapshot cam taken Live reverts to its snapshot loop on manual Stop as well
  as auto-stop; `getSnapshot` has a 30s timeout; tiles show Ring's honest
  capture age.
- A failed snapshot keeps the last good frame on screen ("retrying...");
  interval-only retry to spare batteries (0.1.7).
- The unused second ffmpeg (~224 MB) was excluded from the installer (0.1.7).
- Live cams no longer die ~5 min after a manual restart: Go-Live auto-stop is
  armed only for Snapshot-mode cams; the live video's seek bar is hidden
  (0.1.8).
