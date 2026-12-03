# CR option key levels for ATAS X

## Preview 1.4.0-preview.5: collapsible insight panels

ES and NQ panels start expanded. Click the minus button at the right of the
header to minimize to a draggable title bar; click plus to restore. Both the
visual and detailed text modes support this, independently per indicator instance.
Minimizing does not stop updates or hide main-chart levels. It is a per-instance
runtime state; reopening an indicator starts expanded.

This update preserves the existing serialized assembly identity and saved service
addresses. It does not replace a configured hosted URL with the default local NQ
address. When upgrading from a hosted package, keep the ES and NQ URLs supplied by
the server operator; NQ may require a distinct path on the same host. This UI change
does not deploy or modify either engine, calculations, ranks, basis, or licensing.

## NQ preview 1.4.0-preview.1

Adds a second indicator, **CR NQ option key levels**, backed by **NDXP** rather than
SPX options. The existing ES entry and assembly identity 1.2.0.0 remain compatible.
See [NQ setup and source limits](NQ-README.zh-CN.md). This is a local preview, not a
deployment of NDXP to the author's hosted SPX service.

The native launcher accepts an OPRA key through a masked field and saves it in one
nonsynchronizing local macOS Keychain item. Later opens load it automatically without
refilling the field. It writes no plaintext key file or command-line secret and
discards raw child output. The launcher/owned Process and engine retain ordinary
in-memory key references while running. Closing the window hides it; explicit Quit
stops its owned child. A menu-bar entry supports show, start, stop, replace and forget.
No OS login item is installed. CR1 signature/machine/expiry checks remain unchanged.
NDXP responses and caches must explicitly identify their underlying and NDX units;
legacy unidentified SPX responses are admitted only by the ES indicator.

The volume/Gamma score and C/P ranking formula are shared with the author engine.
NQ uses a ±1200 NDX-point strike window and ±800-point zero-gamma search, with a
1-point search grid. This adapts the ES ±300/±200 point windows without converting
QQQ prices. NQ window admission is per cut, so later spot moves cannot expand an
earlier cut's ranked pool. NQ profiles retain every active ranked strike, including
C1/C2/P1/P2 outside the old ±110-point profile window. ES numerical output is covered
by a frozen synthetic-chain fixture generated with the unmodified author core.

NDXP quiet trade/update minutes remain counted as sparse records with continuity
**not proven**; they do not trigger the SPX missing-minute retry heuristic. No prints
are fabricated. Historical downloads remain cost-checked against USD 0.00 by default.

Offline checks:

```sh
python -m unittest discover -s tools/atas_gex/engine/tests -v
TT_DOTNET_TOOLCHAIN=/path/to/toolchain bash tools/atas_gex/plugin/build.sh
swiftc tools/atas_gex/native/HealthStatus.swift tools/atas_gex/native/tests/HealthStatusTests.swift -o /tmp/nq-health-tests
/tmp/nq-health-tests
```

## Release 1.3.0 (2026-10-14)

Version `1.3.0` (released from preview.6, same code) adds the optional "6 · 关键位洞察" panel and main-chart C1/P1 display debounce.
The original engine algorithm, ranking, mapping and licence are preserved. C1/P1 rendering uses a
separate display projection; source rows and the original strike distribution are unchanged.
The assembly identity remains 1.2.0.0 so saved ATAS settings keep their type binding.

- Default visual panel: paired C1/C2 and P1/P2 strength bars use a shared magnitude scale.
  "高于C2/P2" is the percentage magnitude lead divided by the runner-up, not a probability.
  Missing/stale profiles remain unavailable. Values use the author's scaled Vol GEX units.
- A configurable gap threshold defaults to 5%. Below it the raw pair is yellow and labeled
  "接近". Display debounce is enabled by default: a new leader must strictly exceed the
  threshold at two consecutive minute cuts before a verified switch is shown. First-cut
  candidates retain the held displayed position. A one-cut reversal produces no switch pair.
- Rank arrows show frozen old/new mapped prices and ET time. A ✓ marker meets both
  persistence and exact-cut strength conditions; ≈ historical markers meet persistence only
  because the service has no complete past profile. These weaker historical candidates now need
  five full continuous minutes by default (six cuts), suppressing brief multi-minute round trips
  that passed the previous two-cut fallback. "历史缺强度确认（分钟）" adjusts this from 1–30;
  it never shortens the normal confirmation setting. Any unknown cut in a candidate run keeps
  the longer persistence-only requirement, even if later cuts gain exact proof. This delays
  historical display, without changing author ranks or asserting unknown strength. Fully proven
  candidates retain normal strict-strength confirmation. Live unknown strength never confirms.
  Confirmation is placed at its actual final required cut, with no backdating. Pending progress
  shows its effective requirement. The main-chart C1/P1 heat/line
  trails, horizontal guides, right-edge labels and optional past-session close labels use that same
  held/confirmed strike. While pending, the held strike still uses the author's current basis.
  C/P trails sample the cut already available at each candle's start; 1-minute confirmation
  starts on the confirmation candle, aligned with its arrow. Debounced heat has no horizontal
  overhang before that cut and debounced line trails step at the cut. Coarser trails use their
  candle-start sample; the terminal labels/guides use the latest cut available at the visible end.
  Disabling "换位显示防抖" restores original trails, labels and switch annotations.
  Source/profile/原C1/原P1 analysis remains original. A held strike with no exact current magnitude
  has a neutral thin line, never borrowed leader strength or a fabricated heat intensity.
  Other heat levels keep the author's original magnitude normalization.
  Gaps, weak margins, candidate reversals and history/live boundary crossings reset persistence.
  Changing basis mode does not erase SPX rank proof.
  One background-built source/display frame feeds all chart paths; new source/chart context,
  reset and configuration changes cannot briefly fall back to the unfiltered leader.
  Chart arrows require the exact
  1-minute publication candle; a missing candle does not shift an event to a later minute.
  Mapping-only movement gets no rank arrow. At most 64 chart marks are drawn.
- The basis caption reports the actual mapped basis, all four original mapping modes, and
  the previous-minute change separately as Δ. Default mapping is the last five minutes' median.
- Drag the panel header. Position is kept in the indicator's normal saved properties;
  body clicks pass through to the chart. Opacity defaults to 60% and is configurable.
  Width, font, corner and offsets remain configurable; text auto-fits narrow panels.
- The owner removed historical validation after inspecting the initial preview. It is absent
  from both display modes and no longer runs in the background. The disk journal is disconnected.
  Only the latest 32 full received profiles remain in memory for adjacent comparisons.
  Compact cut/row/gap evidence is kept in memory for the newest 10 days (600 cuts per day),
  with bounded admission metadata and a conservative watermark so expiry does not turn a
  formerly observed-live cut into never-observed history. No evidence files are written.
  Historical research logic/checks remain in Core but are not invoked by the installed indicator.
- Detailed text exposes raw strength values and distinguishes strike replacement from basis
  movement. The hosted API does not provide a raw volume/Gamma cause decomposition.
  Confirmed-check symbols are drawn as lines, so the active chart font need not contain ✓.

Build on this host:
`TT_DOTNET_TOOLCHAIN=/Users/toska/.local/share/atas-gex-build/toolchain bash tools/atas_gex/plugin/build.sh`.
The pinned Microsoft .NET 10.0.100 SDK was SHA-512 verified before extraction.

Two parts (ADR-081, task ATAS-GEX-001):

- `engine/` — key-level engine. Hosted at `https://104-234-26-45.sslip.io` (the indicator's default, see `deploy/`);
  locally `http://127.0.0.1:47615`, started with `launch-engine.command`.
  - `core.py`: the final level definitions on the nearest-expiry SPXW contracts only.
  - `feed.py`: Databento OPRA historical (cost-checked, ceiling USD 0 by default) and live.
  - `server.py`: archive → cache → on-request download for past sessions; live session for today.
  - `parity_check.py`: compares `core.py` with the archived final series.
- `plugin/` — ATAS X indicator `CR.OptionKeyLevels.dll`. `plugin/build.sh` builds and tests it with the
  pinned offline .NET SDK; `install-plugin.command` copies it to
  `~/Library/Application Support/ATAS/Indicators/` (ATAS X hot-loads it; Indicators → Custom).

Data and logs: `Trading Terminal Data/research/atas-gex/` (`levels/<day>.json`, `opra/<day>/`, `engine.log`).

## Licence

`engine/license.py` issues and checks licences (`CR1.<payload>.<signature>`, ECDSA P-256). The private key
lives outside the repository in `Trading Terminal Data/research/atas-gex/license/` (`private.json`, mode 600);
`public.json` there is the key embedded in `plugin/src/Core/License.cs`. Losing or regenerating the private
key invalidates every issued licence.

    python engine/license.py issue --name "<who>" --exp 2027-01-31 [--machine <code>] [--no-live]
    python engine/license.py verify <token>
    python engine/license.py revoke <id>          # takes effect on the next request, no restart

The indicator checks signature, expiry and machine binding and draws nothing without a valid licence. It
sends the token as `X-CR-License` (and `X-CR-Machine`); the engine checks it again, answers 401 without a
valid one, and serves the current session only to licences with `live`. The check inside the DLL can be
patched out by a determined user; the engine's check is the one that withholds data, so it only protects
anything when the engine runs where the user cannot change it. `--no-license` disables it for development.

Release package: `./package-release.sh` → `release/CR-OptionKeyLevels-ATASX-macOS-v<version>.zip`.

## Contract

`GET /v1/levels?day=YYYY-MM-DD&after=<epoch s>` → `state` (`ready`, `live`, `waiting`, `queued`,
`building`, `unavailable`, `error`), `final`, `epoch`, `columns`, `rows`. One row per minute cut
09:31…15:59 ET; all values are SPX index points; `em` is a distance from `spot`. Rows are append-only
within an `epoch`. `GET /v1/health` reports the live connection and the cost estimated so far.

The indicator maps SPX to the chart: level + basis, basis = chart price at the cut − `spot`, by default
the median of the latest five minutes' samples.

## Measured, 2026-10-09

- `parity_check.py`, all 66 archived days: 0 days with differences (every column, every minute).
- Nearest-expiry download path vs archive, 2026-09-30: 389 rows, 0 differing.
- Live gateway replay of 2026-10-08 vs the historical path: 389 rows, 1 differing (the first cut:
  the replayed first quote bar lacks contracts whose quote had not changed since the open).
- Cutting the session after 200 minutes gives the same first 200 rows as the full day.
- A session downloaded hours after its close had a 10-minute hole that was gone on the next
  download; the engine now counts session minutes without a quote bar or a print, downloads again,
  and keeps a recent day provisional (not cached, asked for again after 15 minutes) while holes remain.
- Indicator: build 0 warnings, 161 logic checks pass, ATAS X 8.0.15 loads the DLL
  ("No Windows references found"). Not yet seen drawing on a chart.

## Limits

- Regular session only; nothing is drawn outside 09:31–15:59 ET.
- Starting the engine mid-session replays the day through the live gateway first (about 3–5 minutes).
- +Γ/−Γ are the round-4 EMO approximation; they are not Hermes values.
