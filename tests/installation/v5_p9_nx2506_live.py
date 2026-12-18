"""P9 installed NX2506 2506.1700 Full regression through the public MCP entry."""
import argparse
import json
from pathlib import Path
import traceback

from v5_p4_t37_live import build_verified_handoff
from v5_p8_t47_live import T47McpClient, _redact_profile
from v5_p9_ug11_live import Acceptance, check_idle, uid


CASES = (
    "case_1_nx2506_public_entry_and_47_tools",
    "case_2_nx2506_shared_modeling_regression",
    "case_3_nx2506_save_reopen_and_v3_reference",
    "case_4_nx2506_clean_return",
    "case_5_nx2506_standalone_journal_and_readback",
)


class NX2506Acceptance(Acceptance):
    def shared_modeling(self):
        # apply prepares, executes and verifies each plan against its live binding.
        self.apply("nx_prepare_datum_plane", origin_mm=[0, 0, 0], normal=[0, 0, 1], x_axis=[1, 0, 0])
        self.apply("nx_prepare_spatial_curve", curve_type="line",
                   start_mm=[200, 0, 0], end_mm=[200, 0, 50])
        sketch, box = self.box(0, width=40, height=30, depth=20)
        bid = box["body_id"]
        measurements = self.widen(sketch, bid)

        section = self.rectangle(0, 0, 10, 10, origin=[200, 0, 0])
        guide_curve, = self.part["spatial_curves"]
        sweep = self.apply("nx_prepare_sweep", sketch_id=section, path_curve_ids=[guide_curve["journal_id"]],
                           profile_output="solid", orientation_mode="transport", twist_angle_deg=0)
        native = sweep["native_definition"]
        assert native["native_orientation_option"] == "Fixed"
        assert sweep["geometry"]["status"] == "SAMPLED_GEOMETRY_AND_TOPOLOGY_MATCH"
        sweep_volume = self.volume(native["body_id"], 5000)
        assert len(self.part["bodies"]) == 2
        self.passed(2, **measurements, sweep_volume_mm3=sweep_volume)
        return bid

    def run_modeling(self, args):
        tools = self.client.list_tools()
        names = {tool["name"] for tool in tools}
        assert len(tools) == len(names) == 47
        assert {"nx_run_journal", "nx_get_journal"} <= names
        ready = self.read("nx_ensure_ready")
        assert ready["state"] == "READY" and ready["ready"] is True
        status = self.read("nx_bridge_status")
        check_idle(status, "HUMAN_OWNED")
        identity = json.loads(args.events.with_name("bridge-identity.json").read_text(encoding="utf-8"))
        assert identity["bridge_family"] == "NX2506" and identity["build"] == "2506.1700"
        assert status["model_adapter_scope"] == identity["model_adapter_scope"] == "native_model"
        pid, self.epoch = status["pid"], status["session_epoch"]
        assert pid == identity["pid"] and self.epoch == identity["session_epoch"]
        assert ready["bridge_status"]["session_epoch"] == self.epoch
        self.summary.update(pid=pid, session_epoch=self.epoch, model_adapter_scope=status["model_adapter_scope"])
        nonce = uid()
        assert self.read("nx_bridge_ping", nonce=nonce)["nonce"] == nonce
        check_idle(self.read("nx_get_capabilities"), "HUMAN_OWNED")

        # Session, part and face reads all require the binding returned by takeover.
        path = args.work_part.resolve(strict=True)
        takeover = self.read("nx_takeover", authorize=True, artifact_scope="saved_independent_copy",
                             expected_pid=pid, expected_session_epoch=self.epoch, expected_part_path=str(path))
        self.creds = {key: takeover[key] for key in ("ownership_id", "binding_epoch")}
        try:
            caps = self.read("nx_get_capabilities")
            check_idle(caps, "AI_OWNED")
            assert caps["model_write_enabled"] is True
            self.clean_part(path)
            faces = self.read("nx_query_faces", **self.creds, revision_id=self.part["revision_id"],
                              selector="all_planar")
            assert not self.part["bodies"] and faces["candidate_count"] == 0
            self.passed(1, tool_count=len(tools), initial_faces=faces["candidate_count"])
            box_id = self.shared_modeling()
            # Save rotates credentials. Reopen checks and V3 reads use the new binding.
            self.save_and_analyze(args.save_dir, box_id)
        finally:
            if not self.summary.get("in_flight"):
                current = self.read("nx_bridge_status")
                check_idle(current, "AI_OWNED")
                assert current["pid"] == pid and current["session_epoch"] == self.epoch
                returned = self.read("nx_return", **self.creds)
                end = self.read("nx_bridge_status")
                assert returned["writes_halted"] is False and int(returned["in_flight"]) == 0
                self.summary["return_status"] = build_verified_handoff(returned, end, pid, self.epoch)
                self.summary["halted"] = end["writes_halted"]
        self.passed(4, **self.summary["return_status"])


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--start-mcp", required=True)
    parser.add_argument("--phase", choices=("modeling", "journal"), required=True)
    parser.add_argument("--work-part", type=Path)
    parser.add_argument("--save-dir", type=Path)
    parser.add_argument("--journal-dir", type=Path)
    parser.add_argument("--events", type=Path, required=True)
    parser.add_argument("--summary", type=Path, required=True)
    args = parser.parse_args()
    if not __debug__:
        parser.error("Live acceptance requires assertions enabled")
    modeling = args.phase == "modeling"
    if modeling and not (args.work_part and args.save_dir):
        parser.error("modeling requires --work-part and --save-dir")
    if not modeling and not args.journal_dir:
        parser.error("journal requires --journal-dir")

    summary = dict(platform="NX2506", phase=args.phase, cases=[], verdict="FAIL")
    if modeling:
        summary.update(halted=True, reopen_verified=False)
        args.events.write_text("", encoding="utf-8")
    command = ["pwsh.exe", "-NoProfile", "-NonInteractive", "-File", args.start_mcp]
    try:
        client = T47McpClient(command, args.events, "NX2506")
        try:
            client.initialize()
            client.record_event("initialize", phase=args.phase)
            run = NX2506Acceptance(client, summary, CASES)
            if modeling:
                run.run_modeling(args)
            else:
                run.journal(args.journal_dir)
        finally:
            client.close()
        summary["verdict"] = "V5_P9_NX2506_MODELING_PASS" if modeling else "V5_P9_NX2506_JOURNAL_PASS"
    except Exception as exc:
        frame = traceback.extract_tb(exc.__traceback__)[-1]
        summary["error"] = _redact_profile(f"{exc!r} in {frame.name} at line {frame.lineno}")
        raise RuntimeError(summary["error"]) from None
    finally:
        args.summary.write_text(json.dumps(_redact_profile(summary), ensure_ascii=False, indent=2, allow_nan=False),
                                encoding="utf-8")
    print(summary["verdict"])


if __name__ == "__main__":
    main()
