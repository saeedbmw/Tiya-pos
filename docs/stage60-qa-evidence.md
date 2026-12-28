# Stage 60 — QA evidence

Status: software QA runs passed; physical hardware is not certified by these runs.

## Verified commit
- Application/test commit: b02cd880a387ed0ac62d0a59933e7914cea66ded
- WPF Windows Smoke: https://github.com/saeedbmw/Tiya-pos/actions/runs/52259861790 — success
- Integration Build: https://github.com/saeedbmw/Tiya-pos/actions/runs/52259861729 — success
- Integration artifact: https://github.com/saeedbmw/Tiya-pos/actions/runs/52259861729/artifacts/18035421777

## WPF evidence
The workflow compiled the harness and completed interactive UI Automation. The log reports that both protected inputs received the expected length, the modal returned True, and the initial manager was created and authenticated. The harness verifies an authenticated manager session. No physical payment terminal or printer was connected.

## Integration evidence
The release verification and smoke steps passed and uploaded evidence. The logs report Final Stage60 Batch 100, manager and seller authentication, concurrent sale idempotency, crash recovery, SQLite integrity, Persian RTL invoice PDF, backup/restore, recovery cache, operations smoke, and WPF startup.

## Scope and remaining limitations
- Card terminal connection remains deferred; fail-closed negative coverage passed, not physical terminal acceptance.
- Physical printer acceptance was not established by the WPF run.
- This record documents the runs above; it is not an independent rerun or a formal production deployment approval.

## Documentation commit regression check
- Tested branch head: `1219ae5e9f6d4cc84733b600bd88b240f3079fe9` (README status alignment).
- Integration #19: https://github.com/saeedbmw/Tiya-pos/actions/runs/52260749752 — success; release verification, smoke tests and evidence upload passed.
- WPF #22: https://github.com/saeedbmw/Tiya-pos/actions/runs/52260749754 — success; interactive bootstrap automation step passed.
- Integration artifact: https://github.com/saeedbmw/Tiya-pos/actions/runs/52260749752/artifacts/18036221398 — 440560 bytes, expires 2027-03-28, SHA-256 `32231daf3b6da30038e0aff0bfcdbcdbfec2260d88a21d98fbbf69f0cb172822`.
- No WPF artifact was returned for this run; WPF result is recorded via the completed workflow steps. This regression check does not establish physical hardware acceptance or deployment approval.

## Final documentation-head regression check
- Tested commit: `0e49728de048d5fc11c6559171a4ca13618910a2`.
- Integration #20: https://github.com/saeedbmw/Tiya-pos/actions/runs/52261051357 — success; all 10 job steps passed, including release verification and evidence upload.
- WPF #23: https://github.com/saeedbmw/Tiya-pos/actions/runs/52261051413 — success; all 9 job steps passed, including Windows UI Automation bootstrap login.
- Verified from GitHub workflow job step results. This record does not independently revalidate the artifact hash or physical hardware, and is not production deployment approval.

## Final evidence-documentation commit regression check
- Tested commit: `1f3663c49bd0f266c7bdfdd6c0c11d3f43433365`.
- Integration #21: https://github.com/saeedbmw/Tiya-pos/actions/runs/52262530818 — success; all job steps passed, including release verification, smoke tests, and evidence upload.
- WPF Windows Smoke #24: https://github.com/saeedbmw/Tiya-pos/actions/runs/52262530802 — success; all job steps passed, including Windows UI Automation bootstrap login.
- Both workflow conclusions and all job-step conclusions were fetched from GitHub Actions. Hardware acceptance and production deployment approval remain outside this evidence.
