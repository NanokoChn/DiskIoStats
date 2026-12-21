namespace DiskIoStats.Models;

/// <summary>
/// 磁盘卡片的状态语义。展示文案(<c>StatusText</c>)可以本地化,
/// 业务判断与 XAML <c>DataTrigger</c> 只认本枚举,不再反查中文文案。
/// </summary>
public enum DiskStatusKind
{
    /// <summary>尚未拿到首个有效采样(物理盘初始"待采样")。</summary>
    WarmingUp,

    /// <summary>正常。</summary>
    Normal,

    /// <summary>本轮缺测,没有有效差分。</summary>
    Missing,

    /// <summary>读写偏高。</summary>
    Alert
}
