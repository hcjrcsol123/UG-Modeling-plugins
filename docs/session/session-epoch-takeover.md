# Session-bound takeover contract

`nx_takeover` accepts an optional `expected_session_epoch` in canonical
`<positive PID>:<positive UTC start ticks>` form, with the PID equal to
`expected_pid`. The tick value is the .NET `DateTime` UTC tick count from the
current bridge session identity; historical session values are invalid.

When present, the host sends only the distinct wire command
`ownership.takeover_if_session` with the epoch as a required field. A bridge
without this command returns `UNKNOWN_COMMAND`; the host must not retry using
`ownership.takeover`. Under its lifecycle lock, the bridge compares the
supplied PID and epoch against its startup-captured process metadata before
changing ownership, incrementing the binding epoch, queuing work, or calling
the model adapter. A mismatch returns `SESSION_MISMATCH`; missing or malformed
fields return `INVALID_REQUEST`. Existing `UNKNOWN` and write-halt guards apply.

Requests without an epoch continue to use `ownership.takeover` without
session-generation enforcement. A successful strict takeover returns the
matching `session_epoch`, and standard ownership, binding, freeze, and
manual-recovery rules still apply.
