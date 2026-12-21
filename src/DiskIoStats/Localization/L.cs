using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using DiskIoStats.Helpers;
using DiskIoStats.Models;

namespace DiskIoStats.Localization;

/// <summary>
/// 本地化服务(Task 1):内嵌 JSON 语言包 + 静态访问入口。
/// zh-CN 是源语言与最终回退语言;解析为英文时额外加载 en-US 作为当前字典。
/// 所有字典读取与切换都在同一把锁内完成,避免 UI 线程与后台线程交叉读到半初始化状态。
/// 语言包加载失败只记日志并回退空字典,绝不抛异常打断启动。
/// </summary>
public static class L
{
    /// <summary>简体中文(源语言,也是最终回退语言)。</summary>
    public const string ZhCn = "zh-CN";

    /// <summary>英文(美国)。</summary>
    public const string EnUs = "en-US";

    /// <summary>跟随系统 UI 语言。</summary>
    public const string System = "System";

    /// <summary>简体中文自称 endonym(下拉固定展示,不随当前语言变化)。</summary>
    public const string ZhCnEndonym = "简体中文";

    /// <summary>英文自称 endonym(下拉固定展示,不随当前语言变化)。</summary>
    public const string EnUsEndonym = "English";

    /// <summary>内嵌资源逻辑名模板,与 DiskIoStats.csproj 中固定的 LogicalName 保持一致。</summary>
    private const string ResourceNamePrefix = "DiskIoStats.Localization.";

    private static readonly object SyncRoot = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>当前语言字典;null 表示尚未初始化(首次访问时惰性加载 zh-CN)。</summary>
    private static Dictionary<string, string>? _current;

    /// <summary>zh-CN 回退字典;null 表示尚未初始化。</summary>
    private static Dictionary<string, string>? _fallback;

    private static string _currentLanguage = ZhCn;

    /// <summary>
    /// 解析后的当前语言,只可能是 <see cref="ZhCn"/> 或 <see cref="EnUs"/>。
    /// 未初始化时默认为 <see cref="ZhCn"/>,保证未调用 Initialize 的旧单元测试仍按中文行为断言。
    /// </summary>
    public static string CurrentLanguage
    {
        get
        {
            lock (SyncRoot)
            {
                return _currentLanguage;
            }
        }
    }

    /// <summary>当前是否为英文。</summary>
    public static bool IsEnglish => string.Equals(CurrentLanguage, EnUs, StringComparison.Ordinal);

    /// <summary>
    /// 根字体族:英文优先 Segoe UI,中文优先 Microsoft YaHei UI,次选字体兜底另一语言字符。
    /// </summary>
    public static string RootFontFamilyName =>
        IsEnglish ? "Segoe UI, Microsoft YaHei UI" : "Microsoft YaHei UI, Segoe UI";

    /// <summary>
    /// 解析生效语言:显式 zh-CN / en-US(忽略大小写)直接返回;
    /// 其他值(System / null / 空 / 非法)按系统 UI 语言判定——zh 开头(含 zh-TW/zh-HK/zh-Hans/zh-Hant)
    /// 归为 zh-CN,其余一律 en-US。
    /// </summary>
    public static string ResolveLanguage(string? setting, CultureInfo? systemUiCulture = null)
    {
        if (!string.IsNullOrEmpty(setting))
        {
            if (string.Equals(setting, ZhCn, StringComparison.OrdinalIgnoreCase)) return ZhCn;
            if (string.Equals(setting, EnUs, StringComparison.OrdinalIgnoreCase)) return EnUs;
        }

        var culture = systemUiCulture ?? CultureInfo.CurrentUICulture;
        if (culture is not null)
        {
            if (string.Equals(culture.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase))
            {
                return ZhCn;
            }
            if (!string.IsNullOrEmpty(culture.Name)
                && culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return ZhCn;
            }
        }

        return EnUs;
    }

    /// <summary>
    /// 初始化本地化字典:始终加载 zh-CN 作为回退,目标为 en-US 时再加载 en-US 作为当前字典。
    /// 应在创建任何窗口之前调用。
    /// </summary>
    public static void Initialize(string? setting, CultureInfo? systemUiCulture = null)
    {
        ApplyLanguage(ResolveLanguage(setting, systemUiCulture));
    }

    /// <summary>
    /// 语言下拉选项:System 项用当前语言文案,zh-CN / en-US 固定用自称 endonym,
    /// 保证用户误切到英文后仍能一眼认出并切回中文。每次调用重新生成,System 文案跟随当前语言。
    /// </summary>
    public static IReadOnlyList<LocalizedOption> CreateLanguageOptions() => new[]
    {
        new LocalizedOption(System, Get("Language.System")),
        new LocalizedOption(ZhCn, ZhCnEndonym),
        new LocalizedOption(EnUs, EnUsEndonym)
    };

    /// <summary>
    /// 保存设置后是否需要提示重启:仅当"新设置解析出的实际语言"与"当前运行语言"不同才提示。
    /// 纯函数,不读全局状态:currentLanguage 为空时以旧设置解析结果为基准。
    /// 例如 System ↔ zh-CN(中文系统上解析结果相同)不提示,zh-CN → en-US 才提示。
    /// </summary>
    public static bool ShouldPromptRestartForLanguageChange(
        string? oldSetting,
        string? newSetting,
        string? currentLanguage,
        CultureInfo? systemUiCulture = null)
    {
        var running = string.IsNullOrEmpty(currentLanguage)
            ? ResolveLanguage(oldSetting, systemUiCulture)
            : currentLanguage!;
        return !string.Equals(ResolveLanguage(newSetting, systemUiCulture), running, StringComparison.Ordinal);
    }

    /// <summary>取当前语言文本;未命中时回退 zh-CN,仍未命中返回缺失标记而不抛异常。</summary>
    public static string Get(string key) => Lookup(key);

    /// <summary><see cref="Get"/> 的别名,便于在代码里与 XAML 的 {loc:Tr} 对应。</summary>
    public static string Tr(string key) => Lookup(key);

    /// <summary>
    /// 取模板并用 <see cref="CultureInfo.CurrentCulture"/> 格式化。
    /// 模板非法或参数不匹配时记日志并返回原模板,保证 UI 不因文案缺陷崩溃。
    /// </summary>
    public static string Format(string key, params object?[] args)
    {
        var template = Get(key);
        if (args is null) return template;

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (Exception ex)
        {
            // 占位符索引越界、格式串非法等文案缺陷:记录日志便于定位,但不打断调用方。
            ErrorLogger.Log(ex, "L.Format");
            return template;
        }
    }

    /// <summary>
    /// 单复数选择:英文按 |count| == 1 取单数键,其余取复数键;中文无单复数,统一走单数键。
    /// 参数格式化与 <see cref="Format"/> 一致。
    /// </summary>
    public static string Plural(string singularKey, string pluralKey, long count, params object?[] args)
    {
        // Math.Abs(long.MinValue) 会抛 OverflowException,单独兜底为"非 1",保持不抛出的约定。
        var useSingular = !IsEnglish || (count != long.MinValue && Math.Abs(count) == 1);
        return Format(useSingular ? singularKey : pluralKey, args);
    }

    /// <summary>加载指定语言的内嵌字典(供单测校验键集合与内容)。</summary>
    internal static IReadOnlyDictionary<string, string> LoadDictionaryForTesting(string lang) => LoadDictionary(lang);

    /// <summary>取指定语言的全部键(供单测校验两份语言包键集合一致)。</summary>
    internal static IReadOnlyCollection<string> GetAllKeys(string lang) => LoadDictionary(lang).Keys;

    /// <summary>测试 seam:直接切换到指定语言(仅接受 zh-CN / en-US,其他值按 zh-CN 处理)。</summary>
    internal static void SetLanguageForTesting(string lang)
    {
        ApplyLanguage(string.Equals(lang, EnUs, StringComparison.OrdinalIgnoreCase) ? EnUs : ZhCn);
    }

    /// <summary>测试 seam:复位到未初始化状态,下一次读取会惰性重新加载 zh-CN。</summary>
    internal static void ResetForTesting()
    {
        lock (SyncRoot)
        {
            _current = null;
            _fallback = null;
            _currentLanguage = ZhCn;
        }
    }

    private static void ApplyLanguage(string target)
    {
        lock (SyncRoot)
        {
            var fallback = LoadDictionary(ZhCn);
            _fallback = fallback;
            _current = string.Equals(target, EnUs, StringComparison.Ordinal) ? LoadDictionary(EnUs) : fallback;
            _currentLanguage = target;
        }
    }

    private static string Lookup(string? key)
    {
        var lookupKey = key ?? string.Empty;
        lock (SyncRoot)
        {
            EnsureLoaded();
            if (_current is not null && _current.TryGetValue(lookupKey, out var current) && current is not null)
            {
                return current;
            }
            if (_fallback is not null && _fallback.TryGetValue(lookupKey, out var fallback) && fallback is not null)
            {
                return fallback;
            }
        }

        return $"[missing:{lookupKey}]";
    }

    /// <summary>首次访问时惰性加载 zh-CN,保证未调用 Initialize 的调用方仍拿到中文文案。</summary>
    private static void EnsureLoaded()
    {
        if (_fallback is not null) return;

        var fallback = LoadDictionary(ZhCn);
        _fallback = fallback;
        _current = fallback;
        _currentLanguage = ZhCn;
    }

    private static Dictionary<string, string> LoadDictionary(string lang)
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        var resourceName = $"{ResourceNamePrefix}{lang}.json";

        try
        {
            using var stream = typeof(L).Assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                ErrorLogger.Log(new InvalidOperationException($"未找到内嵌语言包资源:{resourceName}"), "L.LoadDictionary");
                return empty;
            }

            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, JsonOptions);
            if (parsed is null)
            {
                ErrorLogger.Log(new InvalidOperationException($"语言包解析结果为空:{resourceName}"), "L.LoadDictionary");
                return empty;
            }

            return new Dictionary<string, string>(parsed, StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            // 语言包缺失/损坏不得让应用崩溃:记日志并回退空字典,所有键走 [missing:key] 标记。
            ErrorLogger.Log(ex, "L.LoadDictionary");
            return empty;
        }
    }
}
