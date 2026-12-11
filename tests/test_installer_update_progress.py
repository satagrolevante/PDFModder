"""Exercise the Windows installer's real update window, bytes and silent entry point."""
import hashlib
import os
from pathlib import Path
import re
import subprocess
import zipfile

import pytest


ROOT = Path(__file__).resolve().parents[1]
pytestmark = pytest.mark.skipif(
    os.name != 'nt', reason='Requires Windows WinForms and the Framework C# compiler')


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using PdfModderInstallation;

class InstallerProgressHarness {
    const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    static T Control<T>(Form form, string name) where T : System.Windows.Forms.Control {
        return (T)form.Controls.Find(name, true)[0];
    }
    static int Entry(params string[] args) {
        return (int)typeof(Program).GetMethod("Main", Static).Invoke(null, new object[] { args });
    }
    static void OptionsContract() {
        var automatic = Options.Parse(new[] { "--update" });
        Check(automatic.Update && !automatic.Silent && automatic.Launch && automatic.Report != null,
            "Update must automatically show progress and launch by default");
        foreach (string[] args in new[] {
            new[] { "--silent", "--update", "--no-launch" },
            new[] { "--update", "--no-launch", "--silent" } }) {
            var silent = Options.Parse(args);
            Check(silent.Silent && silent.Update && !silent.Launch, "Explicit silent/no-launch was lost");
        }
        Check(!Options.Parse(new[] { "--update", "--no-launch" }).Launch, "Visible update ignored --no-launch");
        var manual = Options.Parse(new string[0]);
        Check(!manual.Silent && !manual.Update && !manual.Launch, "Manual installation defaults changed");
    }
    static void ExtractPayload(string directory) {
        Directory.CreateDirectory(directory);
        var observed = new List<int>();
        var result = new Result();
        string finalMessage = null;
        Action<int, string> progress = delegate(int percent, string message) {
            Check(percent >= 0 && percent < 100, "Copy claimed final completion");
            Check(observed.Count == 0 || percent >= observed[observed.Count - 1], "Measured progress moved backwards");
            observed.Add(percent); finalMessage = message;
        };
        var retry = new FileAccessRetry(progress, 5000);
        typeof(Installer).GetMethod("Extract", Static).Invoke(null, new object[] { directory, progress, result, retry });
        Check(result.files == 9 && observed.Count >= 2 && observed[0] == 0 && observed[observed.Count - 1] == 99,
            "Payload files or bounded byte progress missing");
        Check(finalMessage.Contains("9 de 9") && finalMessage.Contains("MiB") && finalMessage.Contains("SHA-256"),
            "Final measured-byte and verified-file details missing");
    }
    static void VerifyWhileExclusivelyOpen(string source, string destination, string expected) {
        long count = 0; int chunks = 0;
        Action<int> measured = delegate(int bytes) { Check(bytes > 0, "Empty byte callback"); count += bytes; chunks++; };
        MethodInfo verify = typeof(Installer).GetMethod("VerifyWrittenFile", Static);
        byte[] data = File.ReadAllBytes(source);
        var file = new ExpectedFile { Hash = expected, Relative = "Desinstalar.exe", Size = data.Length };
        using (var staged = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
            staged.Write(data, 0, data.Length);
            try {
                using (File.OpenRead(destination)) { }
                throw new Exception("Test did not enforce exclusive access on Windows");
            } catch (IOException ex) {
                Check(unchecked((uint)ex.HResult) == 0x80070020, "Expected a Windows sharing violation");
            }
            verify.Invoke(null, new object[] { staged, file, measured });
            Check(count == data.Length && chunks > 1, "The staged bytes were not verified");
            staged.Position = 0;
            staged.WriteByte((byte)(data[0] ^ 1));
            try {
                verify.Invoke(null, new object[] { staged, file, null });
                throw new Exception("Altered bytes passed verification");
            } catch (TargetInvocationException ex) {
                Check(ex.InnerException is IOException && ex.InnerException.Message.Contains("SHA-256"),
                    "Wrong failure for altered staged bytes");
            }
        }
    }
    static void CheckFileAccessRetry(string path, string expected) {
        int waits = 0;
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) {
            var retry = new FileAccessRetry(delegate(int percent, string message) {
                Check(percent < 0 && message.Contains("comprobarlo") && message.Contains(path), "Retry phase missing");
                waits++;
                locked.Dispose();
            }, 200);
            using (var opened = retry.Run<FileStream>("abrir el archivo para comprobarlo", path, () => File.OpenRead(path)))
            using (var algorithm = SHA256.Create()) {
                string digest = BitConverter.ToString(algorithm.ComputeHash(opened)).Replace("-", "").ToLowerInvariant();
                Check(digest == expected && waits == 1, "Released file was not checked after the wait");
            }
        }
        int attempts = 0;
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) {
            var retry = new FileAccessRetry(delegate { }, 200);
            try {
                using (retry.Run<FileStream>("comprobar el archivo", path, delegate {
                    attempts++;
                    return File.OpenRead(path);
                })) { }
                throw new Exception("A persistent lock did not fail");
            } catch (IOException ex) {
                Check(attempts == 2 && ex.Message.Contains(path) && ex.InnerException is IOException,
                    "A persistent lock did not preserve the path and diagnostic");
            }
        }
        attempts = 0;
        var denied = new FileAccessRetry(delegate { }, 200);
        denied.Run("crear el archivo", path, delegate {
            if (++attempts == 1) throw new UnauthorizedAccessException("Temporary access denial");
        });
        Check(attempts == 2, "Temporary access denied was not retried");
        var unrelated = new FileAccessRetry(delegate { throw new Exception("Non-access failure was retried"); }, 200);
        try {
            unrelated.Run("comprobar el archivo", path, delegate { throw new IOException("Checksum mismatch"); });
            throw new Exception("A checksum failure was ignored");
        } catch (IOException ex) {
            Check(ex.Message == "Checksum mismatch", "Checksum failure was replaced");
        }
    }
    static void ReserveDestinations(string target) {
        const string pending = ".pdfmodder-installation.pending", marker = ".pdfmodder-installation.json";
        bool fresh;
        string first = Installer.ReserveFreshDestination(target, out fresh);
        Check(fresh && first == target && File.Exists(Path.Combine(first, pending)), "Initial reservation failed");
        string document = Path.Combine(first, "personal.pdf");
        File.WriteAllText(document, "Keep this document");
        string second = Installer.ReserveFreshDestination(target, out fresh);
        Check(fresh && first != second && Path.GetDirectoryName(second) == Path.GetDirectoryName(first),
            "The retry reused the incomplete installation");
        Check(File.Exists(Path.Combine(second, pending)) && !File.Exists(Path.Combine(second, marker)),
            "The retry was incorrectly marked complete");
        Check(File.ReadAllText(document) == "Keep this document", "A retry modified the previous directory");

        File.WriteAllText(Path.Combine(second, marker),
            new JavaScriptSerializer().Serialize(new { application_id = "PDFModder.Windows.PerUser" }));
        File.Delete(Path.Combine(second, pending));
        Check(Installer.ReserveFreshDestination(second, out fresh) == second && !fresh,
            "A recognized installation could not be selected for repair");
    }

    static void RenderProgress() {
        using (var form = new InstallerWindow(new Options { Update = true, Launch = false })) {
            var meter = Control<ProgressBar>(form, "installationProgress");
            MethodInfo show = typeof(InstallerWindow).GetMethod("ShowProgress", Instance);
            show.Invoke(form, new object[] { 40, "Measured" });
            Check(meter.Value == 40 && meter.Style == ProgressBarStyle.Continuous, "Measured mode incorrect");
            show.Invoke(form, new object[] { -1, "Waiting" });
            Check(meter.Value == 40 && meter.Style == ProgressBarStyle.Marquee && meter.MarqueeAnimationSpeed > 0,
                "Waiting phase must animate without inventing a percent");
            show.Invoke(form, new object[] { 20, "Older observation" });
            Check(meter.Value == 40, "Meter moved backwards");
            show.Invoke(form, new object[] { 100, "Report not saved yet" });
            Check(meter.Value == 99, "Non-final callback reached 100");
            Check(!Control<CheckBox>(form, "launchApplication").Checked, "Update window ignored --no-launch");
        }
    }
    static void AutomaticFailure(string directory, string report) {
        var options = Options.Parse(new[] { "--update", "--no-launch", "--dir", directory, "--report", report });
        bool shown = false, completed = false; Exception failure = null;
        using (var form = new InstallerWindow(options))
        using (var timer = new System.Windows.Forms.Timer { Interval = 25 }) {
            var close = Control<Button>(form, "closeButton");
            var meter = Control<ProgressBar>(form, "installationProgress");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            form.Shown += delegate {
                try {
                    Check(form.Visible && !close.Enabled && !form.ControlBox && meter.Style == ProgressBarStyle.Marquee,
                        "Automatic progress was not visible and protected before work");
                    form.Close();
                    Check(!form.IsDisposed && form.Visible, "Early close interrupted automatic update");
                    shown = true;
                } catch (Exception ex) { failure = ex; }
                timer.Start();
            };
            timer.Tick += delegate {
                if (failure != null) {
                    if (close.Enabled) { timer.Stop(); form.Close(); }
                    return;
                }
                try {
                    Check(watch.Elapsed.TotalSeconds < 15, "Automatic update did not finish");
                    if (!close.Enabled) { form.Close(); Check(!form.IsDisposed, "Close interrupted update"); return; }
                    Check(form.ExitCode == 1 && meter.Value < 100 && meter.Style != ProgressBarStyle.Marquee,
                        "Failed update claimed success or kept animating");
                    var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(report, Encoding.UTF8));
                    Check(data.ContainsKey("ok") && !(bool)data["ok"] && data.ContainsKey("error"), "Final failure report missing");
                    Check(Control<TextBox>(form, "installationStatus").Text.Contains(report), "Report location not shown");
                    Check(Control<Button>(form, "openReportButton").Visible, "Open report was unavailable after failure");
                    completed = true;
                } catch (Exception ex) { failure = ex; if (!close.Enabled) return; }
                timer.Stop(); form.Close();
            };
            Application.Run(form);
        }
        if (failure != null) throw failure;
        Check(shown && completed, "Update did not automatically run through completion");
    }
    static void CompletionWindow(bool success) {
        Exception failure = null; bool confirmed = false, closed = false;
        using (var form = new InstallerWindow(new Options { Update = false, Launch = false }))
        using (var timer = new System.Windows.Forms.Timer { Interval = 25 }) {
            var watch = new System.Diagnostics.Stopwatch();
            var status = Control<TextBox>(form, "installationStatus");
            var closeTimer = (System.Windows.Forms.Timer)typeof(InstallerWindow).GetField("successCloseTimer", Instance).GetValue(form);
            typeof(InstallerWindow).GetProperty("ExitCode", Instance).GetSetMethod(true).Invoke(form, new object[] { success ? 0 : 1 });
            form.Shown += delegate {
                try {
                    watch.Start(); status.Text = success ? "Verified files and saved report" : "Installation failed";
                    typeof(InstallerWindow).GetMethod("ShowSuccessfulCompletion", Instance).Invoke(form, null);
                    if (success) {
                        Check(status.Text.Contains("Instalación completada correctamente") && status.Text.Contains("cerrará automáticamente"),
                            "Visible success confirmation missing");
                        Check(status.Text.Contains("Verified files and saved report") && closeTimer.Enabled,
                            "Completion removed diagnostic details or did not schedule close");
                        Check(Control<ProgressBar>(form, "installationProgress").Value == 100, "Successful completion did not reach 100");
                    } else {
                        Check(!closeTimer.Enabled && status.Text == "Installation failed", "Failure was disguised as success or scheduled to close");
                    }
                    confirmed = true;
                } catch (Exception ex) { failure = ex; }
                timer.Start();
            };
            timer.Tick += delegate {
                if (failure != null || !success) { timer.Stop(); form.Close(); return; }
                if (watch.Elapsed.TotalSeconds > 7) {
                    failure = new Exception("Success window did not close automatically"); timer.Stop(); form.Close();
                }
            };
            form.FormClosed += delegate {
                closed = true;
                if (success && failure == null && watch.ElapsedMilliseconds < 2500)
                    failure = new Exception("Success confirmation disappeared before it could be read");
            };
            Application.Run(form);
        }
        if (failure != null) throw failure;
        Check(confirmed && closed, "Completion window was not exercised");
    }
    [STAThread] static int Main(string[] args) {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        try {
            if (args[0] == "options") OptionsContract();
            else if (args[0] == "extract") ExtractPayload(args[1]);
            else if (args[0] == "verify-open-file") VerifyWhileExclusivelyOpen(args[1], args[2], args[3]);
            else if (args[0] == "retry-file") CheckFileAccessRetry(args[1], args[2]);
            else if (args[0] == "reserve") ReserveDestinations(args[1]);
            else if (args[0] == "render") { Application.EnableVisualStyles(); RenderProgress(); }
            else if (args[0] == "complete") { Application.EnableVisualStyles(); CompletionWindow(true); }
            else if (args[0] == "failure-view") { Application.EnableVisualStyles(); CompletionWindow(false); }
            else if (args[0] == "gui") {
                System.Windows.Forms.Control.CheckForIllegalCrossThreadCalls = true;
                Application.EnableVisualStyles(); AutomaticFailure(args[1], args[2]);
            }
            else if (args[0] == "silent") {
                Check(Entry("--silent", "--update", "--unknown-option") == 1, "Silent parse failure exit changed");
                Check(Entry("--silent", "--update", "--no-launch", "--dir", args[1], "--report", args[2]) == 1,
                    "Silent installation failure exit changed");
                Check(File.Exists(args[2]), "Silent final report missing");
            }
            else throw new Exception("Unknown harness mode");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
'''


@pytest.fixture(scope='module')
def installer_harness(tmp_path_factory):
    work = tmp_path_factory.mktemp('installer-progress')
    source = ROOT / 'installer' / 'PdfModderInstaller.cs'
    critical_block = re.search(
        r'static readonly string\[\] Critical = \{(.*?)\};',
        source.read_text(encoding='utf-8-sig'), re.S).group(1)
    names = re.findall(r'"([^"]+)"', critical_block)
    assert len(names) == 9
    payload = {name: ((bytes(range(256)) * 4096) if index == 0 else name.encode())
               for index, name in enumerate(names)}
    archive = work / 'payload.zip'
    inventory = work / 'payload.tsv'
    rows = []
    with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED) as stream:
        for name, content in payload.items():
            member = 'PDFModder/' + name
            stream.writestr(member, content)
            rows.append(f'{hashlib.sha256(content).hexdigest()}\t{len(content)}\t{member}\n')
    inventory.write_text(''.join(rows), encoding='utf-8')
    harness = work / 'ProgressHarness.cs'
    harness.write_text(HARNESS, encoding='utf-8-sig')
    compiler = Path(os.environ.get('SystemRoot', 'C:/Windows')) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    if not compiler.exists():
        pytest.skip('Windows Framework C# compiler is not installed')
    executable = work / 'InstallerProgressHarness.exe'
    command = [compiler, '/nologo', '/platform:x64', '/target:exe', '/main:InstallerProgressHarness',
               '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll',
               '/reference:System.Web.Extensions.dll', '/reference:System.IO.Compression.dll',
               '/reference:System.IO.Compression.FileSystem.dll', '/out:' + str(executable),
               '/resource:' + str(archive) + ',PDFModderPayload.zip',
               '/resource:' + str(inventory) + ',PDFModderPayload.tsv', source, harness]
    result = subprocess.run([str(value) for value in command], cwd=work, capture_output=True,
                            text=True, timeout=45, creationflags=subprocess.CREATE_NO_WINDOW)
    assert result.returncode == 0, result.stdout + result.stderr
    return executable, payload


def run_harness(installer_harness, *args):
    executable, _ = installer_harness
    try:
        result = subprocess.run([str(executable), *map(str, args)], capture_output=True,
                                text=True, timeout=25, creationflags=subprocess.CREATE_NO_WINDOW)
    except subprocess.TimeoutExpired:
        pytest.fail('Installer stopped responding or displayed an unexpected modal dialog')
    assert result.returncode == 0, result.stdout + result.stderr


def test_update_options_preserve_explicit_silent_and_no_launch(installer_harness):
    run_harness(installer_harness, 'options')


def test_copy_and_disk_sha256_report_actual_bytes_below_final_completion(installer_harness, tmp_path):
    destination = tmp_path / 'extracted'
    run_harness(installer_harness, 'extract', destination)
    _, payload = installer_harness
    for name, content in payload.items():
        assert (destination / name).read_bytes() == content


def test_verification_reads_the_staged_file_even_when_a_second_open_is_denied(installer_harness, tmp_path):
    source = tmp_path / 'payload.bin'
    staged = tmp_path / 'Desinstalar.exe'
    data = bytes(range(256)) * 4096
    source.write_bytes(data)
    run_harness(installer_harness, 'verify-open-file', source, staged, hashlib.sha256(data).hexdigest())
    assert staged.read_bytes() == bytes([data[0] ^ 1]) + data[1:]


def test_locked_uninstaller_is_retried_and_then_verified(installer_harness, tmp_path):
    executable = tmp_path / 'Desinstalar.exe'
    content = b'Installer payload used to test a real Windows sharing violation'
    executable.write_bytes(content)
    run_harness(installer_harness, 'retry-file', executable, hashlib.sha256(content).hexdigest())
    assert executable.read_bytes() == content


def test_meter_handles_indeterminate_phases_without_fake_completion(installer_harness):
    run_harness(installer_harness, 'render')


def test_retry_reserves_a_new_location_and_preserves_partial_installation(installer_harness, tmp_path):
    run_harness(installer_harness, 'reserve', tmp_path / 'PDF Modder versión nueva')


def test_success_confirmation_closes_window_automatically_without_user_input(installer_harness):
    run_harness(installer_harness, 'complete')


def test_failure_remains_visible_without_scheduling_a_success_close(installer_harness):
    run_harness(installer_harness, 'failure-view')


@pytest.mark.parametrize('mode', ['gui', 'silent'])
def test_update_failure_preserves_documents_and_writes_report(installer_harness, tmp_path, mode):
    destination = tmp_path / 'unrecognized-existing-folder'
    destination.mkdir()
    document = destination / 'personal.pdf'
    document.write_bytes(b'User document must remain unchanged')
    report = tmp_path / 'failed-update.json'
    run_harness(installer_harness, mode, destination, report)
    assert document.read_bytes() == b'User document must remain unchanged'
    assert set(destination.iterdir()) == {document}
    assert not list(tmp_path.glob('.pdfmodder-stage-*'))
