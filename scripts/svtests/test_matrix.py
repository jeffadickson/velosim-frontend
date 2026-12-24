"""Exercise the actual sv-tests runner protocol and negative-result boundaries."""
import os
import tempfile
from pathlib import Path
import unittest
from unittest.mock import patch

from matrix import classify
from Vfe import Vfe


class Contracts(unittest.TestCase):
    def test_verdict(self):
        self.assertEqual(classify("")["outcome"], "incompatible")
        for rc, negative, outcome in [(0, 0, "accepted"), (0, 1, "missed-negative"),
                                      (1, 0, "rejected"), (1, 1, "rejected-review"),
                                      (128, 1, "abnormal"), (-9, 1, "abnormal")]:
            text = (f"rc: {rc}\nshould_fail: {negative}\nmode: parsing\ntags: 12\n"
                    "should_fail_because: invalid\n\ncmd\nerror\n")
            self.assertEqual(classify(text)["outcome"], outcome)
            warning = text + "warning: earlier message\nelaboration error: unresolved\ncontext\n"
            self.assertEqual(classify(warning)["diagnostic"], ["elaboration error: unresolved", "context"])

    def test_modes(self):
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ, VFE_PORT="cpp", VFE_EXE="vfe"):
            runner = Vfe()
            params = dict(files=[__file__], top_module="dut", incdirs=["a b"], defines=["W=7"])
            for mode, flag in [("elaboration", "--uhdm"), ("parsing", "--parse-only"), ("preprocessing", "-E")]:
                runner.prepare_run_cb(tmp, dict(params, mode=mode))
                self.assertIn(flag, runner.cmd)
                self.assertEqual(runner.cmd[-5:], ["-I", "a b", "-D", "W=7", __file__])
            with self.assertRaises(ValueError):
                runner.prepare_run_cb(tmp, dict(params, mode="parsing", files=[]))

    def test_busy_host_deadlines(self):
        with patch.dict(os.environ, VFE_PORT="cs", VFE_EXE="vfe"), \
                patch("BaseRunner.BaseRunner.run_subprocess", return_value=("log", 0)):
            for requested, effective in [("30", "300"), ("300", "900"), ("600", "1800")]:
                params = dict(mode="parsing", timeout=requested)
                Vfe().run_subprocess(".", params)
                self.assertEqual((params["declared_timeout"], params["timeout"]), (requested, effective))
            with self.assertRaises(ValueError):
                Vfe().run_subprocess(".", dict(mode="parsing", timeout="0"))

    def test_missing_model_and_crash(self):
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ, VFE_PORT="rs", VFE_EXE="vfe"):
            runner = Vfe()
            runner.artifact = Path(tmp) / "design.uhdm"
            for status, expected in [(0, 128), (71, 128), (-11, 128), (1, 1)]:
                with patch("BaseRunner.BaseRunner.run_subprocess", return_value=("log", status)):
                    self.assertEqual(runner.run_subprocess(tmp, {"mode": "elaboration", "timeout": "30"})[1], expected)
            runner.artifact.write_bytes(b"x")
            with patch("BaseRunner.BaseRunner.run_subprocess", return_value=("log", 0)):
                self.assertEqual(runner.run_subprocess(tmp, {"mode": "elaboration", "timeout": "30"})[1], 0)


if __name__ == "__main__":
    unittest.main()
