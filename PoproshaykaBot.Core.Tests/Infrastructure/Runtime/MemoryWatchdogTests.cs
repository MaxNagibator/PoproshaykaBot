using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Runtime;
using PoproshaykaBot.Core.Tests.Server;
using System.ComponentModel;
using System.Diagnostics;

namespace PoproshaykaBot.Core.Tests.Infrastructure.Runtime;

[TestFixture]
public sealed class MemoryWatchdogTests
{
    [Test]
    public void Без_доступа_к_счётчикам_нужен_резервный_замер_вместо_нуля()
    {
        using var unavailable = new SafeProcessHandle();

        Assert.That(ProcessTree.TryReadPrivateBytes(unavailable), Is.Null);
    }

    [Test]
    public void Память_дочернего_процесса_учитывается_по_имени_даже_при_цикле_в_снимке()
    {
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sort.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;

        try
        {
            var actual = ProcessTree.SnapshotParentMap();
            var fallback = ProcessTree.SnapshotParentMapWithToolHelp();
            var parents = new Dictionary<int, int>
            {
                [child.Id] = actual[child.Id],
                [Environment.ProcessId] = child.Id,
            };
            var direct = ProcessTree.TryReadPrivateBytes(child.SafeHandle);
            var result = ProcessTree.ChildProcesses(new RecordingLogger<MemoryWatchdog>(), parents).Single();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(direct, Is.Positive);
                Assert.That(fallback[child.Id], Is.EqualTo(Environment.ProcessId));
                Assert.That(result.Name, Is.EqualTo(child.ProcessName));
                Assert.That(result.Count, Is.EqualTo(1));
                Assert.That(result.Bytes, Is.Positive);
            }
        }
        finally
        {
            child.StandardInput.Close();
            child.WaitForExit();
        }
    }

    [TestCase(typeof(OutOfMemoryException))]
    [TestCase(typeof(Win32Exception))]
    public void Ошибка_своего_процесса_пропускает_тик_а_следующий_снова_проверяет_порог(Type errorType)
    {
        var logger = new RecordingLogger<MemoryWatchdog>();
        var sink = new MemoryUsageSink();
        var exception = (Exception)Activator.CreateInstance(errorType)!;
        var flushed = false;
        var stopped = false;
        const long overSelfLimit = (1L << 30) + 1;
        var reads = 0;
        using var watchdog = new MemoryWatchdog(logger, () => flushed = true, sink,
            () => ++reads == 1 ? throw exception : overSelfLimit,
            () =>
            {
                Assert.That(flushed, Is.True);
                stopped = true;
            });

        watchdog.Check();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sink.Last, Is.Null);
            Assert.That(sink.CaptureHistory().Single().Stage, Is.EqualTo(MemorySampleStage.OwnProcess));
            Assert.That(logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Exception, Is.SameAs(exception));
            Assert.That(stopped, Is.False);
        }

        watchdog.Check();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reads, Is.EqualTo(2));
            Assert.That(sink.Last?.SelfBytes, Is.EqualTo(overSelfLimit));
            Assert.That(sink.Last?.SelfThresholdBytes, Is.EqualTo(1L << 30));
            Assert.That(sink.Last?.TotalThresholdBytes, Is.EqualTo(2L << 30));
            var sample = sink.CaptureHistory()[^1];
            Assert.That(sample.Stage, Is.EqualTo(MemorySampleStage.Complete));
            Assert.That(sample.AvailableCommitBytes, Is.GreaterThanOrEqualTo(0));
            Assert.That(sample.SystemProcessCount, Is.Positive);
            Assert.That(stopped, Is.True);
        }
    }
}
