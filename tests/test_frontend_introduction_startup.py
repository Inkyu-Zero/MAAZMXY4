"""Regression for a refused startup connection leaving the queue in Stop state."""
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
import zipfile


ROOT = Path(__file__).resolve().parents[1]
MANIFEST = json.loads((ROOT / 'frontend/upstream.json').read_text(encoding='utf8'))
CACHE = (ROOT / MANIFEST['cache_directory']).parent
ARCHIVE = CACHE / f"mfa-source-{MANIFEST['commit'][:7]}.zip"
DOTNET = CACHE / 'dotnet-sdk/dotnet.exe'
PATCHES = [json.loads((ROOT / p).read_text(encoding='utf8')) for p in MANIFEST['patches']]


def patched_source(path):
    """Replay the manifest on the pinned archive in memory, without touching the build tree."""
    with zipfile.ZipFile(ARCHIVE) as archive:
        raw = archive.read(f"MFAAvalonia-{MANIFEST['commit']}/MFAAvalonia/{path}")
    source = raw.decode('utf-8-sig').replace('\r\n', '\n')
    for patch in PATCHES:
        if patch['path'] != 'MFAAvalonia/' + path:
            continue
        for step in patch.get('steps', [patch]):
            if source.count(step['find']) != 1:
                raise AssertionError(step['description'])
            source = source.replace(step['find'], step['replace'])
    return source


class IntroductionStartupTests(unittest.TestCase):
    def test_no_eager_startup_queue_writes(self):
        # The first patch of the original startup hook intentionally enqueues.
        # All three callers must now transfer ownership to a guarded Start.
        deferred = []
        for patch in PATCHES:
            steps = patch.get('steps', [patch])
            if any('StartWithPreparation(' in step['replace'] for step in steps):
                deferred.extend(steps)
        self.assertEqual(sum(s['find'].count('vm.Processor.TaskQueue.Enqueue(') for s in deferred), 4)
        for step in deferred:
            self.assertNotIn('TaskQueue.Clear(', step['replace'])
            self.assertNotIn('vm.Processor.TaskQueue.Enqueue(', step['replace'])

    @unittest.skipUnless(ARCHIVE.exists(), 'requires cached MFAAvalonia source archive')
    def test_automatic_work_is_skipped_but_ui_initialization_survives(self):
        with ARCHIVE.open('rb') as stream:
            self.assertEqual(hashlib.file_digest(stream, 'sha256').hexdigest(), MANIFEST['archive_sha256'])
        manager = patched_source('Extensions/MaaFW/MaaProcessorManager.cs')
        root = patched_source('Views/Windows/RootView.axaml.cs')
        shot = patched_source('ViewModels/Pages/ScreenshotViewModel.cs')
        self.assertNotIn('.TaskQueue.Enqueue(', root + shot)
        self.assertRegex(manager, r'LoadInstanceConfigCore\(\);\s+if \(!.*SkipAutomaticStartup\)\s+.*TryAutoStartOnce')
        self.assertRegex(manager, r'WarmupConnectionSelection\(MaaProcessor\? processor\)\s+{\s+if \(.*SkipAutomaticStartup\) return;')
        self.assertIn('!skipAutomaticStartup && AppRuntime.IsAutoStart', root)
        self.assertIn('!skipAutomaticStartup && globalStartEnabled', root)
        self.assertIn('!skipAutomaticStartup && !Convert.ToBoolean(GlobalConfiguration.GetValue(ConfigurationKeys.NoAutoStart', root)
        self.assertIn('if (!command.AutoStart || MFAAvalonia.Services.IntroductionSession.IsActive)', root)
        start = root.index('else if (!skipAutomaticStartup)')
        connect = root.index('Name = "连接检测"', start)
        self.assertLess(connect, root.index('vm.InitializeControllerOptions();', start))
        self.assertLess(connect, root.index('foreach (var task in vm.TaskItemViewModels)', start))

    @unittest.skipUnless(ARCHIVE.exists(), 'requires cached MFAAvalonia source archive')
    def test_controller_initialization_cannot_probe_the_desktop(self):
        queue = patched_source('ViewModels/Pages/TaskQueueViewModel.cs')
        controller = queue[queue.index('partial void OnCurrentControllerChanged'):queue.index('private void SyncSelectedControllerToCurrentController')]
        self.assertRegex(controller, r'if \(!ConfigurationManager.IsSwitching && !.*SkipAutomaticStartup\)\s+{\s+Refresh\(\);')
        # SkipAutomaticStartup is also true immediately after returning to the real
        # profile. Only the lesson itself may block explicit connection commands.
        self.assertRegex(queue, r'if \(!.*IntroductionSession.IsActive\s+&& !_suppressAutoConnect')
        for method in ('Refresh', 'Reconnect', 'TryReadAdbDeviceFromConfig', 'GetScriptRecordingWindows'):
            with self.subTest(method=method):
                self.assertRegex(queue, rf'\b{method}\([^\n]*\)\s+{{\s+if \(MFAAvalonia.Services.IntroductionSession.IsActive\b')

    @unittest.skipUnless(ARCHIVE.exists() and DOTNET.exists(), 'requires pinned source and local .NET 10 SDK')
    def test_denied_and_busy_requests_cannot_publish_their_preparation(self):
        source = patched_source('Extensions/MaaFW/MaaProcessor.cs')
        methods = source[source.index('    public void Start(bool onlyStart'):source.index('    private async Task RunTaskChainAsync')]
        with tempfile.TemporaryDirectory(prefix='introduction-start-') as tmp:
            folder = Path(tmp)
            (folder / 'Program.cs').write_text(FIXTURE.replace('@@METHODS@@', methods), encoding='utf8')
            project = folder / 'Test.csproj'
            project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
                               '<TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable>'
                               '<ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>', encoding='utf8')
            result = subprocess.run([str(DOTNET), 'run', '--project', str(project)], capture_output=True,
                                    text=True, encoding='utf8', errors='replace', timeout=90)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


FIXTURE = r'''
using System.Collections.ObjectModel;
using MFAAvalonia.Services;

var p = new Processor();
ScriptStudioGuard.Blocked = true;
p.StartWithPreparation(onlyStart: true, checkUpdate: false, new MFATask("connect"));
if (p.TaskQueue.Count != 0 || p.ViewModel.IsRunning || LoggerHelper.Busy != 0) throw new Exception("refused");
ScriptStudioGuard.Blocked = false;
p.Initialize = false;
p.StartWithPreparation(true, false, new MFATask("rejected"));
if (p.TaskQueue.Count != 0 || p.ViewModel.IsRunning) throw new Exception("invalid resource");
p.Initialize = true;
p.StartWithPreparation(true, false, new MFATask("connect"), new MFATask("capture"));
p.StartWithPreparation(true, false, new MFATask("another"));
if (!p.ViewModel.IsRunning || LoggerHelper.Busy != 1 ||
    !p.TaskQueue.Select(t => t.Name).SequenceEqual(["connect", "capture"])) throw new Exception("wrong owner");

record MFATask(string Name);
record DragItemViewModel;
class Processor {
    public bool Initialize, IsRunning, _inputOnlyPlayback;
    int _isTaskRunActive;
    public Processor ViewModel => this;
    public Queue<MFATask> TaskQueue = new();
    public List<DragItemViewModel> TaskItemViewModels = [];
    void EnqueueCommand(Func<Task> command) => command().GetAwaiter().GetResult();
    bool InitializeData(Collection<DragItemViewModel> tasks) => Initialize;
    List<DragItemViewModel> FilterExecutableTasks(IEnumerable<DragItemViewModel>? tasks, bool ignore = false) => [];
    Task RunTaskChainAsync(List<DragItemViewModel> tasks, bool only, bool update) => Task.CompletedTask;
    IDisposable? BeginInstanceLogScope(string name, string type) => null;
    void AddLog(string text) { }
@@METHODS@@
}
static class LoggerHelper { public static int Busy; public static void Info(string text) => Busy++; public static void Warning(string text) { } }
static class DispatcherHelper { public static void PostOnMainThread(Action action) => action(); }
namespace MFAAvalonia.Services {
    static class ScriptStudioGuard {
        public static readonly object SyncRoot = new();
        public static bool Blocked;
        public static void ThrowIfCapturing() { if (Blocked) throw new InvalidOperationException("lesson"); }
    }
}
'''
