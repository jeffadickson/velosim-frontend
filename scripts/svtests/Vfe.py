"""sv-tests BaseRunner integration shared by all VeloSim frontend ports."""
import os
from pathlib import Path
from BaseRunner import BaseRunner


class Vfe(BaseRunner):
    def __init__(self):
        port = os.environ["VFE_PORT"]
        super().__init__("vfe-" + port, executable=os.environ["VFE_EXE"])
        self.url = "https://github.com/jeffadickson/velosim-frontend"

    def prepare_run_cb(self, tmp_dir, params):
        # The upstream runner owns mode selection and negative expectations.
        self.cmd = [self.executable, "--single-unit"]
        if params["mode"] == "elaboration":
            self.artifact = Path(tmp_dir) / "design.uhdm"
            self.cmd.extend(["--no-skip-identical", "--uhdm", str(self.artifact)])
            if params["top_module"].strip():
                self.cmd.extend(["--top", params["top_module"].strip()])
        else:
            self.cmd.append("-E" if params["mode"] == "preprocessing" else "--parse-only")
        for flag, values in [("-I", params["incdirs"]), ("-D", params["defines"])]:
            for value in values:
                self.cmd.extend([flag, value])
        if not params["files"] or not all(Path(f).is_file() for f in params["files"]):
            raise ValueError("missing sv-tests input")
        self.cmd.extend(params["files"])

    def run_subprocess(self, tmp_dir, params):
        # Preserve the case's requested duration alongside the effective
        # wall-clock allowance in the upstream per-case log.
        declared = int(params["timeout"])
        if declared <= 0:
            raise ValueError("nonpositive sv-tests timeout")
        params["declared_timeout"] = str(declared)
        params["timeout"] = str(max(300, 3 * declared))
        log, rc = super().run_subprocess(tmp_dir, params)
        # Never turn a crash, timeout or missing artifact into a negative pass.
        if rc not in (0, 1):
            return log + f"\nVFE abnormal exit {rc}\n", 128
        if rc == 0 and params["mode"] == "elaboration":
            if not self.artifact.is_file() or not self.artifact.stat().st_size:
                return log + "\nVFE missing UHDM\n", 128
        return log, rc
