# Local validation — 2026-11-11

Source: ChronoTrading-Platform `22dc808a8ffe84e186ea32dbb56c743cd7b4adfb`, `tools/atas_gex`, 81 tracked files copied through an explicit tracked-file manifest. No ignored build files, environments, keys, issued licences, market archives or account/runtime data were copied. The source checkout was clean before extraction and remained clean afterwards.

## Executed checks

| Check | Result |
| --- | --- |
| `bash plugin/build.sh --no-tests` | .NET 10.0.100; full ATAS indicator compilation; 0 warnings, 0 errors |
| `ATAS_OPTION_PYTHON=/Users/toska/.local/share/atas-nq-engine/venv/bin/python bash scripts/test.sh` | 25 Python tests, 487 C# checks, 13 Swift health checks passed |
| `python3 scripts/test-extraction.py` | Original algorithm/feed/C# implementation preservation, matching public trust anchors, public-key tool update/rejection fixtures passed |
| `swiftc -O native/NqEngineLauncher.swift native/HealthStatus.swift native/OPRAKeyStore.swift -o .build/nq-launcher` | Launcher compiled; not started |
| Bash and Zsh syntax checks on build/test/run/deploy/package/install/launch scripts | Passed |
| Independent read-only extraction review and follow-up | Release guide and Docker template issues corrected; no remaining blocking findings |

Plugin SHA-256 at this validation: `fb4ef428a85548e542fa278bff05efc5e1b7ba2d52b89e632487d743fca46bd9`.

Python test runtime reused an existing interpreter without copying its environment: Python 3.12.14, numpy 2.5.4, scipy 1.18.1, pandas 3.0.6, databento 0.87.0. The inherited dependency pins retain numpy 2.5.3; a fresh dependency installation with every exact pin was not performed. .NET used the existing SDK and read-only ATAS X reference assemblies; no vendor assemblies were packaged.

The first Python run failed its loopback HTTP test because macOS supplied a system HTTP proxy and did not bypass 127.0.0.1. Explicit NO_PROXY/no_proxy for loopback made all 25 tests pass; `scripts/test.sh` now sets those variables. This changed the test environment, not service or calculation semantics. A simulated ConnectionError line is an expected redaction/recovery test, not a real provider connection.

## Extraction adjustments

- New source root, independent README, current self-hosting guide, source provenance and ignore rules; original README retained as historical material.
- Python/env/archive/toolchain defaults no longer point into the parent project. Server credentials require explicit environment or `--env`; archived market inputs require explicit configuration.
- ES default URL is local 47615; NQ stays local 47616. Explicit user-saved service URLs are retained. No original partner service is a default.
- Native NQ launcher has its own app/cache location, reopen/bundle identifiers and Keychain service, so it does not overwrite the prior launcher or read its saved credential. Its data directory is independent. No Keychain integration tests were run or real Keychain items accessed.
- Issuer signature/machine/expiry/live validation is preserved. The new public-only configuration tool allows a source fork to select its own issuer and rebuild; no issuer key/token was generated and no existing default public key was changed.
- Docker named-volume ownership and built-in public-key path corrected following independent review. Docker itself was not built or run.

## Limits

No plugin installation, ATAS chart interaction, Databento account/entitlement check, live/history provider request, remote deployment, GitHub repository, commit, remote or push occurred. Offline tests do not prove chart rendering, Windows support, actual subscriptions, real-time recovery, or source distribution rights. Archive parity against real purchased data was not rerun because those data were intentionally excluded; the frozen synthetic ES fixture did run.

The project is initialized as a local Git repository, with source files uncommitted. Build output is local and ignored. Installation/deployment/package scripts are available but were not executed.
