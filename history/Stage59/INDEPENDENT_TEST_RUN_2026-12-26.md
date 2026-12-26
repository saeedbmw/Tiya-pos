# Independent Script Verification — 2026-12-26

The Stage59 candidate ZIP was extracted into a disposable directory. The following scripts were run independently with Python 3.13.5. These are source/static/script tests, not a .NET build or WPF runtime test.

## Directly rerun: latest stages
| Script | Result |
|---|---:|
| Stage57 | 31/31 PASS |
| Stage58 | 15/15 PASS |
| Stage59 | 8/8 PASS |
| Total | 54/54 PASS |

All three commands exited with code 0 in the independent run.

## Additional selected regression scripts
| Script | Result | Notes |
|---|---:|---|
| Stage20 | PASS | Summary reports 13 static checks and project XML valid |
| Stage24 | 16/17 | Failure: served API wwwroot assets do not match PWA |
| Stage29 | 25/25 | PASS |
| Stage36 | 12/13 | Failure: served assets synchronized |
| Stage37 | ERROR | Missing `src/TiyaPos.WakeGateway/Program.cs` referenced by verifier |
| Stage38 | ERROR | Same missing WakeGateway source path |
| Stage39 | 12/12 | PASS |
| Stage40 | 12/13 | Failure: manager WebSocket requires active device |
| Stage41 | 15/15 | PASS |
| Stage42 | 15/17 | Failures: wake manager WebSocket tracking; post-registration authorization recheck |
| Stage43 | 19/19 | PASS |
| Stage46 | 18/18 | PASS |
| Stage48 | 16/16 | PASS |
| Stage51 | 18/18 | PASS |
| Stage52 | 15/15 | PASS |
| Stage55 | 24/24 | PASS |
| Stage56 | 29/29 | PASS |

## Interpretation and priority
1. Stage24 and Stage36 asset synchronization failures need investigation because they concern PWA-served assets.
2. Stage37/38 reference a WakeGateway project path absent from the Stage59 snapshot. Earlier user decisions explicitly deferred Wake-on-LAN and remote control for v1; those verifiers may be stale/out-of-scope, but the mismatch should be reconciled in test documentation.
3. Stage40/42 failures concern manager WebSocket/device authorization and wake-manager socket handling. Remote live control was explicitly deferred for v1. Do not restore or enable these features merely to satisfy legacy tests; classify the tests against the approved v1 scope.
4. A bulk parallel run with short per-script timeouts was inconclusive for many other scripts; timeouts were not counted as failures or passes.

## Not tested
- `.NET restore/build`
- WPF application launch
- SQLite integration under the desktop runtime
- Windows 10 compatibility on the target HP ZBook
- printer/barcode hardware, payment terminal, WooCommerce, Bale API
- real power-loss recovery and operational store scenarios

The independent run supports the 54/54 latest-stage script results, but does not establish release readiness.
