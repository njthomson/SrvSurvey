# EDDN session integration rewrite

## Goal

Add explicit, global opt-in EDDN sharing without allowing uploader identity or
session state to cross Commander sessions. The implementation must remain safe
across Commander changes, multiple SrvSurvey processes, multiple Elite clients,
temporary network failures, and application restarts, while staying lean and
never blocking the UI thread on disk or network I/O.

## Lifetime model

- `Main` owns one application-lifetime `EDDN` service (`Main.eddn`), created in
  `Main`'s constructor after `Settings.Load()` and disposed in `Main.Dispose`
  right after `removeGame()`. It owns the transport, durable outbox,
  single-reader background persistence writer, and trigger-based runtime safety
  checks.
- Each initialized `Game` owns one `EddnSessionPublisher`. It captures an
  immutable EDDN header containing a SHA-256 hash of that session's Commander
  name (`uploaderID`) and version values, and owns location, body,
  expansion-flag, crew, signal-batch, companion-read, and companion-deduplication
  state.
- Disposing a `Game` cancels its active companion reads and flushes any valid
  `FSSSignalDiscovered` batch captured for that session. Already accepted
  messages remain owned by `EDDN` with their captured header.
- No EDDN component is constructed from `Game`'s static initializer or
  post-processing mode, and no EDDN session reads `Game.activeGame` or mutable
  current-Commander globals.

## Consent and user interface

- EDDN sharing defaults off and is configured from **Configure EDDN Sharing**
  directly above the Inara button on Settings > External Data.
- `FormEddnIntegration` stages the user's choice without saving settings or
  mutating the running service directly. Cancelling `FormSettings` discards it.
- On `FormSettings` save, `Game.settings.Save()` persists the flag alongside all
  other settings; `Main.form.eddn.setEnabled(...)` is applied after saving (or
  before restarting when disabling EDDN alongside a restart-requiring setting).
- The warning states: “Enable EDDN uploads in only one app at a time (for
  example, SrvSurvey or EDMC) to avoid duplicate submissions.”
- Disabling sharing cancels active delivery and deletes pending uploads.

## EDDN policy and schemas

- Uploads use EDDN's live upload endpoint (`https://eddn.edcd.io:4430/upload/`)
  with live production schema references; `/test` schema references are rejected
  on prepare, skipped on upload, and quarantined if found in the local queue.
- Supported journal schemas: `journal/1` (`Docked`, `FSDJump`, `CarrierJump`,
  `Scan`, `Location`, `SAASignalsFound`), `codexentry/1`, `scanorganic/1`
  (`Log`/`Sample` only, with verified body match and exact event-time `Status`
  surface coordinates), `approachsettlement/1`, `dockingdenied/1`,
  `dockinggranted/1`, `fssallbodiesfound/1`, `fssbodysignals/1`,
  `fssdiscoveryscan/1`, `navbeaconscan/1`, `scanbarycentre/1`, and
  `fsssignaldiscovered/1`.
- Supported companion schemas: `commodity/3`, `outfitting/3` (with automatic
  fallback to `outfitting/2` when detailed IDs/prices are absent), `shipyard/2`,
  `fcmaterials_journal/1`, and `navroute/1`.
- Temporary Operations stations (`MarketID` `127000000`–`127999999`) are
  excluded from uploads while still updating tracked system location.
- Tracked body context is cleared on `LeaveBody`, `StartJump`, `FSDJump`,
  `CarrierJump`, and system changes; `Status.BodyName` is accepted only when it
  matches the tracked body or has a matching post-arrival event timestamp.

## Delivery, pacing, and UI-thread safety

- Journal callbacks never wait on disk I/O or outbox locks. `EDDN` hands
  accepted payloads and state transitions to a single-reader background
  `Channel` writer, bounding staged writes to 4,096 messages.
- Multi-process attribution checks are trigger-based inside `EDDN` (5-second
  cached checks on journal events, fresh checks before shared-file reads and
  queued uploads, zero checks when idle or empty) and count only Elite clients
  running under the same Windows user account (`Elite.IsLocalUserProcess()`), so
  `runas` sessions keep uploading.
- Each queued payload is persisted atomically (`WriteThrough` + `Flush(true)` +
  `File.Move`) under `eddn-outbox-v1.json.d` before network upload.
- Pacing matches SrvSurvey-XP: 10s startup delay, 400ms minimum spacing between
  sends, exact HTTP/1.1 + gzip, 20s timeout, per-message exponential backoff
  from 1m to 30m (non-blocking for other due messages), 4,096-message / 64 MiB
  backlog bounds with oldest-first startup loading, and 15-minute aggregated
  success logging.
- An exclusive cross-process outbox lease prevents `-fid` multi-instance writes
  from colliding, avoids acquiring the lease while disabled, and quietly retries
  every 30s if another instance holds it.

## Verification

- EDDN tests live in the existing `SrvSurvey.Tests` (`xunit.v3`,
  `net10.0-windows10.0.17763.0`) project alongside `InaraTests` and
  `QuestAssetsTests` using the existing `InternalsVisibleTo`.
