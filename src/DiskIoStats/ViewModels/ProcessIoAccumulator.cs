namespace DiskIoStats.ViewModels;

/// <summary>
/// 应用级进程 I/O 累计统计,按应用名聚合后维护三档读写量。
/// </summary>
public sealed class ProcessIoAccumulator
{
    private readonly Queue<WindowSample> _window = new();

    public long SinceStartReadBytes { get; private set; }
    public long SinceStartWriteBytes { get; private set; }
    public long LastHourReadBytes { get; private set; }
    public long LastHourWriteBytes { get; private set; }
    public long TodayReadBytes { get; private set; }
    public long TodayWriteBytes { get; private set; }

    public void ApplySample(long readBytes, long writeBytes, DateTime timestamp)
    {
        SinceStartReadBytes += readBytes;
        SinceStartWriteBytes += writeBytes;
        TodayReadBytes += readBytes;
        TodayWriteBytes += writeBytes;

        _window.Enqueue(new WindowSample(timestamp, readBytes, writeBytes));
        LastHourReadBytes += readBytes;
        LastHourWriteBytes += writeBytes;

        var cutoff = timestamp - TimeSpan.FromHours(1);
        while (_window.Count > 0 && _window.Peek().Timestamp < cutoff)
        {
            var old = _window.Dequeue();
            LastHourReadBytes -= old.ReadBytes;
            LastHourWriteBytes -= old.WriteBytes;
        }
    }

    public void ResetToday()
    {
        TodayReadBytes = 0;
        TodayWriteBytes = 0;
    }

    public void ResetSinceStart()
    {
        SinceStartReadBytes = 0;
        SinceStartWriteBytes = 0;
    }

    private readonly struct WindowSample
    {
        public readonly DateTime Timestamp;
        public readonly long ReadBytes;
        public readonly long WriteBytes;

        public WindowSample(DateTime timestamp, long readBytes, long writeBytes)
        {
            Timestamp = timestamp;
            ReadBytes = readBytes;
            WriteBytes = writeBytes;
        }
    }
}
