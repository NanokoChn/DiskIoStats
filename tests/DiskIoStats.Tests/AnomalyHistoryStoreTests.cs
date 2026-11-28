using DiskIoStats.Anomaly;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class AnomalyHistoryStoreTests
{
    [TestMethod]
    public void Constructor_UnwritableDirectory_DoesNotThrow()
    {
        var blocker = Path.GetTempFileName();
        var nested = Path.Combine(blocker, "DiskIoStats");
        try
        {
            var store = new AnomalyHistoryStore(nested);
            var events = store.LoadEvents();
            Assert.AreEqual(0, events.Count);
        }
        finally
        {
            try { File.Delete(blocker); } catch { }
        }
    }
}
