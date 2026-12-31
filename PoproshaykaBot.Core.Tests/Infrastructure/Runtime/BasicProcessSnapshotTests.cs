using PoproshaykaBot.Core.Infrastructure.Runtime;
using System.Runtime.InteropServices;

namespace PoproshaykaBot.Core.Tests.Infrastructure.Runtime;

[TestFixture]
public sealed class BasicProcessSnapshotTests
{
    private const int SizeChanged = unchecked((int)0xC0000004);
    private const int RowSize = 64;

    [Test]
    public void Рост_числа_процессов_между_запросами_не_теряет_последнюю_строку()
    {
        var attempts = 0;
        var child = Environment.ProcessId + 1;

        int Query(int kind, byte[]? buffer, int capacity, out int length)
        {
            Assert.That(kind, Is.EqualTo(252));
            attempts++;
            if (buffer is null || attempts == 2)
            {
                length = capacity + RowSize;
                return SizeChanged;
            }

            length = RowSize * 2;
            WriteRow(buffer, Environment.ProcessId, 0, RowSize);
            WriteRow(buffer.AsSpan(RowSize), child, Environment.ProcessId, 0);

            return 0;
        }

        var parents = BasicProcessSnapshot.TryRead(Query);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(parents, Is.EqualTo(new Dictionary<int, int>
            {
                [Environment.ProcessId] = 0,
                [child] = Environment.ProcessId,
            }));
        }
    }

    [TestCase(unchecked((int)0xC0000003))]
    [TestCase(unchecked((int)0xC0000022))]
    [TestCase(SizeChanged)]
    public void Неподдерживаемый_или_недоступный_запрос_оставляет_обычный_снимок(int status)
    {
        int Query(int _, byte[]? buffer, int capacity, out int length)
        {
            length = capacity;
            return status;
        }

        Assert.That(BasicProcessSnapshot.TryRead(Query), Is.Null);
    }

    [Test]
    public void Без_своего_процесса_снимок_нельзя_считать_полным()
    {
        int Query(int _, byte[]? buffer, int capacity, out int length)
        {
            length = RowSize;
            if (buffer is null)
            {
                return SizeChanged;
            }

            WriteRow(buffer, Environment.ProcessId + 1, 0, 0);
            return 0;
        }

        Assert.That(BasicProcessSnapshot.TryRead(Query), Is.Null);
    }

    [TestCase(1, RowSize)]
    [TestCase(0, 3)]
    [TestCase(RowSize, RowSize + 1)]
    [TestCase(RowSize + 1, RowSize * 2)]
    [TestCase(RowSize * 3, RowSize * 2)]
    [TestCase(RowSize, RowSize * 2)]
    [TestCase(0, int.MaxValue)]
    public void Повреждённая_таблица_не_выдаёт_частичный_результат(int next, int size)
    {
        int Query(int _, byte[]? buffer, int capacity, out int length)
        {
            length = RowSize * 2;
            if (buffer is null)
            {
                return SizeChanged;
            }

            WriteRow(buffer, Environment.ProcessId, 0, next);
            WriteRow(buffer.AsSpan(RowSize), Environment.ProcessId, 0, 0);
            length = size;
            return 0;
        }

        Assert.That(BasicProcessSnapshot.TryRead(Query), Is.Null);
    }

    private static void WriteRow(Span<byte> buffer, int pid, int parent, int next)
    {
        var row = buffer[..RowSize];
        row.Clear();
        BitConverter.TryWriteBytes(row, next);
        var words = MemoryMarshal.Cast<byte, nint>(row);
        words[1] = pid;
        words[2] = parent;
    }
}
