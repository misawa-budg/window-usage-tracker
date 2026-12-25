"""Windows E2E: drives the real Collector, Viewer, startup task and Edge extension.

Runs only in CI by default: it opens and closes windows, registers a startup task and a
browser host, and would conflict with a Collector that records real usage.
"""
import argparse
import ctypes
import hashlib
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import time
import traceback
from datetime import datetime
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw, ImageGrab
from pywinauto import Desktop
from pywinauto.application import Application

CHECKPOINT_SECONDS = 3
RANGES = {"today": "今日", "week": "直近7日"}
MODES = {"services": "サービス別（最前面）", "running": "状態をまとめる", "states": "状態別に見る"}
TASK_NAME = "WinTracker.E2E"
results: list[tuple[str, str]] = []


def wait_for(condition, seconds, what):
    deadline = time.time() + seconds
    while time.time() < deadline:
        value = condition()
        if value:
            return value
        time.sleep(0.3)
    raise AssertionError(f"Timed out after {seconds}s: {what}")


def scenario(name, action):
    print(f"::group::{name}", flush=True)
    try:
        note = action() or ""
        results.append((name, f"✅ {note}"))
    except Exception as error:  # keep going so one failure does not hide the others
        traceback.print_exc()
        ImageGrab.grab().save(OUT / f"failure-{len(results)}.png")
        results.append((name, f"❌ {error}"))
        print(f"::error title={name}::{str(error).splitlines()[0] if str(error) else type(error).__name__}")
    print("::endgroup::", flush=True)


class Bundle:
    """The portable layout, in a path with Japanese characters and a space."""

    def __init__(self, root: Path, build: Path):
        self.root = root
        for name in ("collector", "viewer", "browser-host"):
            shutil.copytree(build / name, root / name)
        shutil.copytree("scripts", root / "scripts")
        shutil.copytree("browser-extension", root / "browser-extension", ignore=shutil.ignore_patterns("tests"))
        (root / "Run-Collector.cmd").write_text("@echo off\n")
        settings = json.loads(Path("WinTracker.Collector/collector.settings.json").read_text("utf-8-sig"))
        settings.update(checkpointIntervalSeconds=CHECKPOINT_SECONDS, enableBrowserTracking=True)
        (root / "collector.settings.json").write_text(json.dumps(settings), "utf-8")
        self.exe = root / "collector" / "WinTracker.Collector.exe"
        self.db = root / "data" / "collector.db"

    def start(self):
        log = open(OUT / "collector.log", "ab")
        process = subprocess.Popen([self.exe], cwd=self.root, stdout=log, stderr=log, creationflags=subprocess.CREATE_NO_WINDOW)
        wait_for(self.db.exists, 15, "Collector creates the database")
        return process

    def run(self, *args):
        return subprocess.run([self.exe, *args], cwd=self.root, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=60)

    def rows(self, exe, state="Active"):
        connection = sqlite3.connect(self.db, timeout=10)
        try:
            found = connection.execute(
                "SELECT state_start_utc, state_end_utc, service_id FROM app_events "
                "WHERE exe_name = ? COLLATE NOCASE AND state = ? ORDER BY state_start_utc", (exe, state)).fetchall()
        finally:
            connection.close()
        return [(parse(start), parse(end), service) for start, end, service in found]


def parse(value):  # .NET "O" has seven fractional digits
    return datetime.fromisoformat(value[:26] + "+00:00").timestamp()


def seconds(rows):
    return sum(end - start for start, end, *_ in rows)


def running(image):
    output = subprocess.run(["tasklist", "/FI", f"IMAGENAME eq {image}", "/NH"], capture_output=True, text=True, errors="replace").stdout
    return image.lower() in output.lower()


def open_window(command):
    process = subprocess.Popen(command)
    window = wait_for(lambda: next(iter(Desktop(backend="win32").windows(process=process.pid, visible_only=True)), None), 20, f"{command} window")
    return process, window


def recording(bundle):
    collector = bundle.start()
    first = second = None
    try:
        first, first_window = open_window("charmap.exe")
        second, second_window = open_window("write.exe" if shutil.which("write.exe") else "mspaint.exe")
        second_name = Path(second.args).name
        first_window.set_focus()
        time.sleep(CHECKPOINT_SECONDS * 4)
        active = bundle.rows("charmap.exe")
        assert seconds(active) >= CHECKPOINT_SECONDS * 2, f"foreground time was not recorded: {active}"
        assert len(active) <= 2, f"an unchanged state was split into {len(active)} rows"

        # Another process holding the database must delay saving, not end or skip recording.
        blocker = sqlite3.connect(bundle.db, timeout=10, isolation_level=None)
        blocker.execute("BEGIN EXCLUSIVE")
        time.sleep(CHECKPOINT_SECONDS * 2 + 2)
        assert collector.poll() is None, "Collector exited while the database was locked"
        blocker.execute("ROLLBACK")
        blocker.close()
        time.sleep(CHECKPOINT_SECONDS * 2 + 2)
        active = bundle.rows("charmap.exe")
        assert active[-1][1] - active[0][0] - seconds(active) < 1, f"time is missing around the lock: {active}"

        first_window.minimize()
        second_window.set_focus()
        time.sleep(CHECKPOINT_SECONDS * 2 + 1)
        assert bundle.rows("charmap.exe", "Minimized"), "minimized state was not recorded"

        duplicate = bundle.run()
        assert "already running" in duplicate.stdout, "a second Collector was not refused"
        assert bundle.run("--stop").returncode == 0, "graceful stop failed"
        assert collector.wait(10) == 0, "Collector did not exit cleanly"
        before = seconds(bundle.rows("charmap.exe", "Minimized"))
        collector = bundle.start()
        time.sleep(CHECKPOINT_SECONDS * 2 + 1)
        assert seconds(bundle.rows("charmap.exe", "Minimized")) > before, "recording did not resume after a restart"
        return f"最前面 {seconds(active):.0f}秒を{len(active)}行で記録（前面: charmap / {second_name}）"
    finally:
        bundle.run("--stop")
        for process in (first, second):
            if process:
                process.kill()


def startup_task(bundle):
    def powershell(script, *args):
        done = subprocess.run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", bundle.root / "scripts" / script, *args],
                              capture_output=True, text=True, errors="replace", timeout=60)
        assert done.returncode == 0, done.stderr
    powershell("Register-CollectorStartupTask.ps1", "-CollectorExePath", bundle.exe, "-TaskName", TASK_NAME)
    try:
        subprocess.run(["schtasks", "/Run", "/TN", TASK_NAME], check=True)
        wait_for(lambda: running("WinTracker.Collector.exe"), 20, "Collector started by the startup task")
        time.sleep(2)
        stopped = bundle.run("--stop")
        assert stopped.returncode == 0, stopped.stderr
    finally:
        powershell("Unregister-CollectorStartupTask.ps1", "-TaskName", TASK_NAME)


def extension_id(path):  # Chromium derives the ID of an unpacked extension from its path
    digest = hashlib.sha256(str(path).encode("utf-16-le")).hexdigest()[:32]
    return "".join(chr(ord("a") + int(digit, 16)) for digit in digest)


def browser(bundle):
    extension = bundle.root / "browser-extension"
    register = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", bundle.root / "scripts" / "Register-BrowserHost.ps1",
                "-Browser", "Edge", "-HostExecutable", bundle.root / "browser-host" / "WinTracker.BrowserHost.exe"]
    subprocess.run([*register, "-ExtensionId", extension_id(extension)], check=True, timeout=60)
    collector = bundle.start()
    edge = next(path for path in (Path(os.environ[name]) / "Microsoft/Edge/Application/msedge.exe" for name in ("ProgramFiles(x86)", "ProgramFiles")) if path.exists())
    process = subprocess.Popen([edge, f"--user-data-dir={bundle.root / 'edge-profile'}", f"--load-extension={extension}",
                                "--disable-features=DisableLoadExtensionCommandLineSwitch", "--no-first-run", "--no-default-browser-check",
                                "--new-window", "https://www.youtube.com/"])
    try:
        wait_for(lambda: any(service == "youtube" for *_, service in bundle.rows("msedge.exe")), 60, "YouTube recorded through the real Edge extension")
        assert collector.poll() is None
        ImageGrab.grab().save(OUT / "edge.png")
    finally:
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True)
        bundle.run("--stop")
        subprocess.run([*register, "-Unregister"], timeout=60)


class Viewer:
    def __init__(self, exe, root, *args):
        self.process = subprocess.Popen([exe, *args], env={**os.environ, "WINTRACKER_HOME": str(root)})
        self.app = Application(backend="uia").connect(process=self.process.pid, timeout=30)
        self.window = self.app.window(title_re="WinTracker.*")
        self.window.wait("visible", 30)
        ctypes.windll.user32.SetWindowPos(self.window.handle, 0, 0, 0, 1400, 1000, 0)
        self.window.set_focus()
        self.ready()

    def text(self, automation_id):
        return self.window.child_window(auto_id=automation_id).window_text()

    def ready(self):
        wait_for(lambda: "更新 " in self.text("StatusTextBlock") or "ありません" in self.text("StatusTextBlock"), 30, f"Viewer finished loading")
        time.sleep(1)

    def choose(self, automation_id, label):
        combo = self.window.child_window(auto_id=automation_id).wrapper_object()
        combo.iface_expand_collapse.Expand()
        item = wait_for(lambda: next(iter(Desktop(backend="uia").window(handle=self.window.handle).descendants(title=label, control_type="ListItem")), None), 10, f"choice {label}")
        item.iface_selection_item.Select()
        if combo.iface_expand_collapse.CurrentExpandCollapseState:
            combo.iface_expand_collapse.Collapse()
        self.ready()

    def texts(self):
        return [item.window_text() for item in self.window.descendants(control_type="Text")]

    def capture(self):
        # Park the pointer so that hover effects and tooltips never appear.
        ctypes.windll.user32.SetCursorPos(1900, 1070)
        time.sleep(0.5)
        root = self.window.rectangle()
        image = ImageGrab.grab((root.left, root.top, root.right, root.bottom))
        status = self.window.child_window(auto_id="StatusTextBlock").rectangle()  # contains the current time
        ImageDraw.Draw(image).rectangle((status.left - root.left - 40, status.top - root.top, status.right - root.left, status.bottom - root.top), fill="black")
        return image.crop((8, 40, image.width - 8, image.height - 8))  # client area only

    def close(self):
        self.process.kill()
        self.process.wait(10)


def capture_all(exe, root, prefix):
    viewer = Viewer(exe, root, "--demo")
    images = {}
    try:
        for range_name, range_label in RANGES.items():
            viewer.choose("RangeComboBox", range_label)
            for mode_name, mode_label in MODES.items():
                viewer.choose("AppDisplayModeComboBox", mode_label)
                texts = viewer.texts()
                assert viewer.text("StatusTextBlock").startswith("DEMO"), viewer.text("StatusTextBlock")
                assert sum(len(text) == 5 and text[2] == ":" for text in texts) > 6, f"no rows are displayed: {texts}"
                name = f"{range_name}-{mode_name}"
                images[name] = viewer.capture()
                images[name].save(OUT / f"{prefix}-{name}.png")
    finally:
        viewer.close()
    return images


def viewer_screens(bundle, base_viewer):
    seeded = bundle.run("seed", "1week", "services", "--demo", "--replace")
    assert "seed completed" in seeded.stdout, seeded.stdout + seeded.stderr
    head = capture_all(bundle.root / "viewer" / "WinTracker.Viewer.exe", bundle.root, "head")
    assert len({image.tobytes() for image in head.values()}) == len(head), "changing the range or mode did not change the screen"
    if not base_viewer:
        return f"{len(head)}画面を撮影"
    base = capture_all(base_viewer, bundle.root, "base")
    changed = []
    for name, image in head.items():
        difference = ImageChops.difference(image.convert("RGB"), base[name].convert("RGB"))
        if difference.getbbox():
            mask = difference.convert("L").point(lambda value: 255 if value else 0)
            count = mask.histogram()[255]
            changed.append(f"{name} ({count}px)")
            Image.composite(Image.new("RGB", image.size, "red"), Image.blend(image.convert("RGB"), Image.new("RGB", image.size), 0.6), mask).save(OUT / f"diff-{name}.png")
    if changed:  # Intended UI changes are legitimate, so this asks for a look instead of failing.
        print(f"::warning title=画面の差分::比較元と表示が異なります: {', '.join(changed)}。成果物の diff-*.png を確認してください。")
        return f"⚠️ 比較元との差分: {', '.join(changed)}"
    return f"{len(head)}画面が比較元と完全一致"


def viewer_real_data(bundle):
    collector = bundle.start()
    viewer = Viewer(bundle.root / "viewer" / "WinTracker.Viewer.exe", bundle.root)
    try:
        assert viewer.text("CollectorStatusTextBlock") == "Collector 起動中"
        assert "charmap" in viewer.texts(), f"recorded app is not displayed: {viewer.texts()}"
        viewer.capture().save(OUT / "real-data.png")
        assert bundle.run("--stop").returncode == 0
        collector.wait(10)
        wait_for(lambda: viewer.text("CollectorStatusTextBlock") == "Collector 未検出", 10, "Viewer notices the stopped Collector")
    finally:
        viewer.close()
        bundle.run("--stop")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--build", type=Path, required=True, help="folder with collector, viewer and browser-host")
    parser.add_argument("--base-viewer", type=Path, help="Viewer executable to compare screenshots with")
    parser.add_argument("--output", type=Path, required=True)
    options = parser.parse_args()
    if os.environ.get("CI") != "true":
        sys.exit("This test controls windows, a startup task and the browser host. Run it in CI only.")
    ctypes.windll.user32.SetProcessDPIAware()
    OUT = options.output.resolve()
    OUT.mkdir(parents=True, exist_ok=True)
    root = Path(os.environ["RUNNER_TEMP"]).resolve() / "利用者 テスト" / "WinTracker"
    bundle = Bundle(root, options.build)
    scenario("記録・DBロック・停止・再起動", lambda: recording(bundle))
    scenario("自動起動（日本語パス）", lambda: startup_task(bundle))
    scenario("Edge拡張によるサービス記録", lambda: browser(bundle))
    scenario("Viewerで実際の記録を表示", lambda: viewer_real_data(bundle))
    scenario("Viewerの全表示モードと画面比較", lambda: viewer_screens(bundle, options.base_viewer))
    summary = "| 項目 | 結果 |\n| --- | --- |\n" + "".join(f"| {name} | {result} |\n" for name, result in results)
    print(summary)
    if path := os.environ.get("GITHUB_STEP_SUMMARY"):
        Path(path).write_text(summary, "utf-8")
    sys.exit(any("❌" in result for _, result in results))
