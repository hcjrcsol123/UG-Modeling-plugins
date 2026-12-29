# Session-bound takeover and recovery contract (V2 / 2.0.0)

## 1. Simplified `nx_takeover` defaults (S06)

All `nx_takeover` parameters are optional in UG-Modeling-plugins V2 (`2.0.0`):

- `authorize`: defaults to `true`. Explicitly passing `false` is rejected.
- `artifact_scope`: defaults to `"current_work_part"`. Both `"current_work_part"` and `"saved_independent_copy"` support full modeling writes when the target work part is writable.
- `expected_part_path`: defaults to `""`. A non-empty path (max 4096 chars) is required only when `artifact_scope` is `"saved_independent_copy"`.
- `expected_pid` and `expected_session_epoch`: optional. When either is omitted, the host queries live `bridge.status` to fill `expected_pid` (when omitted) and `expected_session_epoch` (when the live status reports a canonical value matching `expected_pid:`). When `expected_session_epoch` is supplied without `expected_pid`, the host derives `expected_pid` from the epoch prefix.

## 2. Strict PID / `session_epoch` enforcement (R23)

`expected_session_epoch` uses canonical `<positive PID>:<positive UTC start ticks>` form (max 40 characters, ticks within `DateTime.MaxValue.Ticks`, matching `expected_pid`). Historical values from earlier NX processes are invalid.

Whenever `expected_session_epoch` is present (explicitly provided or auto-bound from live `bridge.status`), the host sends only `ownership.takeover_if_session` with `expected_session_epoch` as a required field. If a bridge does not implement that command and returns `UNKNOWN_COMMAND`, the host must not retry using `ownership.takeover`.

If neither the caller nor live `bridge.status` supplies a matching `session_epoch`, the host sends `ownership.takeover`, which still validates `expected_pid` against the loaded NX process.

Under its `_lifecycle` lock—before changing ownership, incrementing `_bindingEpoch`, queuing work, or calling the model adapter—the bridge compares the supplied `expected_pid` (and `expected_session_epoch` when present) against its startup-captured process metadata. A mismatch returns `SESSION_MISMATCH`; missing or malformed fields return `INVALID_REQUEST`. Existing `OPERATION_OUTCOME_UNKNOWN`, `OWNERSHIP_BUSY`, and `SERVICE_STOPPING` guards still apply.

A successful takeover returns `ownership_id`, `binding_epoch`, `session_epoch`, `load_instance_id`, `revision_id`, and `ownership_state: "AI_OWNED"`.

## 3. Non-blocking read errors and `nx_return` (R21 / S03a)

Read-only inspection calls (`nx_inspect_reference`, `nx_analyze_v3_reference`, `nx_query_faces`, etc.) return normal errors (such as `REFERENCE_READ_FAILED`, `FACE_READ_CONSISTENCY_FAULT`, or `MODEL_READ_FAILED`) when a read fails or reports inconsistency. They **never** set `_writesHalted`, enter `UNKNOWN_FROZEN`, or lock `nx_return`.

`nx_return` (`ownership.return`) always remains callable even when `_writesHalted` or `UNKNOWN_FROZEN` is active (for example after a write timeout or unknown mutation outcome): it clears the halt flag, records `previous_halt_reason`, returns `cleared_write_halt: true`, clears client-side `_unknown_operation_ids`, and transitions cleanly back to `HUMAN_OWNED`.

## 4. Controlled recovery (`nx_unfreeze` / S03a)

`nx_unfreeze` (`ownership.unfreeze`, no arguments) clears bridge `_writesHalted`, halt reason/diagnostics, halted operation blocks, and local client `_unknown_operation_ids` (returned as `cleared_local_unknown_operation_ids` when non-empty):

- If `_ownershipState` was `UNKNOWN_FROZEN` and an active binding/`ownership_id` exists, it restores `AI_OWNED` and re-enables model reads.
- Otherwise, if no active binding exists, it restores `HUMAN_OWNED` with model reads disabled.
- It never closes NX or discards valid session ownership.

For stuck standalone batch journals (`run_journal.exe` and its supervisor tracked in `active.json`), use `nx_terminate_journal` (default `force=true`)—it never touches `ugraf.exe` or the bridge process.
