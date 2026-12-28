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
