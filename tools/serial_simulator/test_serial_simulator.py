"""无窗口运行的退出码。用假串口，不需要 pyserial 和真实端口：python -m unittest discover -s tools/serial_simulator"""
import contextlib
import importlib.util
import io
import sys
import types
import unittest
import unittest.mock
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import serial_simulator as simulator  # noqa: E402


class SerialException(OSError):
    pass


class SerialTimeoutException(SerialException):
    pass


class FakePort:
    """写满 fail_after 次后，下一次写出或读取抛出 error；error 为 None 时一直正常。"""

    def __init__(self, error=None, fail_after=0, on_read=False):
        self.error, self.fail_after, self.on_read = error, fail_after, on_read
        self.writes, self.is_open = 0, True

    @property
    def in_waiting(self):
        if self.error and self.on_read and self.writes >= self.fail_after:
            raise self.error
        return 0

    def write(self, data):
        if self.error and not self.on_read and self.writes >= self.fail_after:
            raise self.error
        self.writes += 1
        return len(data)

    def close(self):
        self.is_open = False


class HeadlessExitCodeTests(unittest.TestCase):
    def setUp(self):
        original = simulator.serial
        self.addCleanup(setattr, simulator, "serial", original)

    def run_headless(self, port, seconds="0.4"):
        def open_port(*_args, **_kwargs):
            if isinstance(port, Exception):
                raise port
            return port

        simulator.serial = types.SimpleNamespace(
            Serial=open_port, SerialException=SerialException, SerialTimeoutException=SerialTimeoutException)
        output = io.StringIO()
        code = 0
        with contextlib.redirect_stdout(output):
            try:
                simulator.main(["--headless", "--port", "FAKE", "--rate", "100", "--seconds", seconds])
            except SystemExit as stop:
                code = stop.code
        return code, output.getvalue()

    def assert_failed(self, port, seconds="30"):
        code, output = self.run_headless(port, seconds)
        self.assertNotIn(code, (0, None), output)
        self.assertIn("串口错误", output)
        self.assertIn("设备已拔出", output)
        self.assertFalse(port.is_open)

    def test_normal_run_exits_with_zero(self):
        port = FakePort()
        code, output = self.run_headless(port)
        self.assertIn(code, (0, None), output)
        self.assertGreater(port.writes, 0)

    def test_error_before_the_first_frame(self):
        self.assert_failed(FakePort(OSError("设备已拔出")))

    def test_error_while_sending(self):
        self.assert_failed(FakePort(SerialException("设备已拔出"), fail_after=5))

    def test_error_while_receiving(self):
        self.assert_failed(FakePort(OSError("设备已拔出"), fail_after=5, on_read=True))

    def test_unexpected_error_in_the_worker(self):
        import threading
        self.addCleanup(setattr, threading, "excepthook", threading.excepthook)
        threading.excepthook = lambda _args: None
        code, output = self.run_headless(FakePort(ValueError("意外"), fail_after=5), "30")
        self.assertNotIn(code, (0, None), output)


class OlderScriptExitCodeTests(unittest.TestCase):
    """仓库根目录的旧示例脚本：打不开串口也算失败。"""

    def test_port_that_cannot_be_opened(self):
        def open_port(*_args, **_kwargs):
            raise SerialException("端口被占用")

        fake = types.SimpleNamespace(Serial=open_port, SerialException=SerialException)
        path = Path(__file__).resolve().parents[2] / "magnetometer_test.py"
        spec = importlib.util.spec_from_file_location("magnetometer_test", path)
        script = importlib.util.module_from_spec(spec)
        output = io.StringIO()
        code = 0
        with unittest.mock.patch.dict(sys.modules, {"serial": fake}), \
                unittest.mock.patch.object(sys, "argv", ["magnetometer_test.py", "--port", "FAKE", "--count", "1"]), \
                contextlib.redirect_stdout(output):
            spec.loader.exec_module(script)
            try:
                script.main()
            except SystemExit as stop:
                code = stop.code
        self.assertIn("无法打开串口", output.getvalue())
        self.assertNotIn(code, (0, None))


if __name__ == "__main__":
    unittest.main()
