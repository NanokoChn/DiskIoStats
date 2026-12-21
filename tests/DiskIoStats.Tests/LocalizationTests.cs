using System.Globalization;
using System.Text.RegularExpressions;
using DiskIoStats.Config;
using DiskIoStats.Localization;

namespace DiskIoStats.Tests;

/// <summary>
/// i18n(Task 1)本地化基础设施测试:语言解析、语言包键集合/占位符一致性、英文零 CJK 泄漏、
/// Get/Format/Plural 回退与边界行为、TrExtension 与根字体族。
/// 所有会改动 L 静态状态的用例都必须在 finally 中 ResetForTesting,避免污染其他测试。
/// </summary>
[TestClass]
public sealed class LocalizationTests
{
    private static readonly Regex CjkRegex = new("[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex PlaceholderRegex = new(@"\{(\d+)\}", RegexOptions.Compiled);

    /// <summary>写死的 Width="78"(排除 MinWidth="78" 等前缀写法)。</summary>
    private static readonly Regex PinnedWidth78Regex = new(@"(?<![A-Za-z])Width=""78""", RegexOptions.Compiled);

    // Task 7:全仓引用零漏键护栏使用的扫描规则。
    private static readonly Regex XamlCommentRegex = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    private static readonly Regex XamlLocTrRegex = new(@"\{loc:Tr\s+([^}]+)\}", RegexOptions.Compiled);
    private static readonly Regex CodeGetRegex = new(@"L\.(?:Get|Tr|Format)\(\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex CodePluralRegex = new(@"L\.Plural\(\s*""([^""]+)""\s*,\s*""([^""]+)""", RegexOptions.Compiled);

    private const string SingularKey = "Common.ItemCountSingular";
    private const string PluralKey = "Common.ItemCountPlural";

    // ===== ResolveLanguage =====

    [TestMethod]
    public void ResolveLanguage_SystemOrEmpty_WithChineseCultures_ReturnsZhCn()
    {
        foreach (var name in new[] { "zh-CN", "zh-TW", "zh-HK", "zh-SG", "zh-Hans", "zh-Hant" })
        {
            var culture = new CultureInfo(name);
            Assert.AreEqual(L.ZhCn, L.ResolveLanguage(L.System, culture), $"System + {name} 应解析为 zh-CN");
            Assert.AreEqual(L.ZhCn, L.ResolveLanguage(null, culture), $"null + {name} 应解析为 zh-CN");
            Assert.AreEqual(L.ZhCn, L.ResolveLanguage(string.Empty, culture), $"空值 + {name} 应解析为 zh-CN");
            Assert.AreEqual(L.ZhCn, L.ResolveLanguage("not-a-language", culture), $"非法值 + {name} 应解析为 zh-CN");
        }
    }

    [TestMethod]
    public void ResolveLanguage_SystemOrEmpty_WithNonChineseCultures_ReturnsEnUs()
    {
        foreach (var name in new[] { "en-US", "ja-JP", "de-DE", "fr-FR" })
        {
            var culture = new CultureInfo(name);
            Assert.AreEqual(L.EnUs, L.ResolveLanguage(L.System, culture), $"System + {name} 应解析为 en-US");
            Assert.AreEqual(L.EnUs, L.ResolveLanguage(null, culture), $"null + {name} 应解析为 en-US");
            Assert.AreEqual(L.EnUs, L.ResolveLanguage(string.Empty, culture), $"空值 + {name} 应解析为 en-US");
            Assert.AreEqual(L.EnUs, L.ResolveLanguage("not-a-language", culture), $"非法值 + {name} 应解析为 en-US");
        }
    }

    [TestMethod]
    public void ResolveLanguage_ExplicitValue_IgnoresCase_AndOverridesSystemCulture()
    {
        var zh = new CultureInfo("zh-CN");
        var en = new CultureInfo("en-US");

        Assert.AreEqual(L.EnUs, L.ResolveLanguage("en-US", zh), "显式 en-US 应覆盖中文系统");
        Assert.AreEqual(L.EnUs, L.ResolveLanguage("EN-us", zh), "显式 en-US 应忽略大小写");
        Assert.AreEqual(L.ZhCn, L.ResolveLanguage("zh-CN", en), "显式 zh-CN 应覆盖英文系统");
        Assert.AreEqual(L.ZhCn, L.ResolveLanguage("ZH-cn", en), "显式 zh-CN 应忽略大小写");
    }

    [TestMethod]
    public void ResolveLanguage_WithoutSystemCulture_UsesCurrentUiCulture()
    {
        var expected = L.ResolveLanguage(L.System, CultureInfo.CurrentUICulture);
        Assert.AreEqual(expected, L.ResolveLanguage(L.System), "未传 systemUiCulture 时应回落到 CurrentUICulture");
    }

    // ===== SettingsStore.NormalizeLanguage / AppSettings =====

    [TestMethod]
    public void NormalizeLanguage_AcceptsWhitelist_IgnoringCase()
    {
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("System"));
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("system"));
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("SYSTEM"));
        Assert.AreEqual(L.ZhCn, SettingsStore.NormalizeLanguage("zh-CN"));
        Assert.AreEqual(L.ZhCn, SettingsStore.NormalizeLanguage("ZH-cn"));
        Assert.AreEqual(L.EnUs, SettingsStore.NormalizeLanguage("en-US"));
        Assert.AreEqual(L.EnUs, SettingsStore.NormalizeLanguage("EN-US"));
    }

    [TestMethod]
    public void NormalizeLanguage_NullEmptyOrUnknown_ReturnsSystem()
    {
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage(null), "null 应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage(string.Empty), "空字符串应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("   "), "纯空白应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("zh"), "非白名单值应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("ja-JP"), "非白名单值应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeLanguage("zh_CN"), "下划线写法不在白名单,应回退 System");
    }

    [TestMethod]
    public void AppSettings_Language_DefaultsToSystem_AndCloneCopiesIt()
    {
        Assert.AreEqual("System", new AppSettings().Language, "Language 默认应为 System");

        var original = new AppSettings { Language = L.EnUs };
        var clone = original.Clone();
        Assert.AreEqual(L.EnUs, clone.Language, "Clone 必须复制 Language");

        clone.Language = L.ZhCn;
        Assert.AreEqual(L.EnUs, original.Language, "修改副本不得影响原对象");
    }

    [TestMethod]
    public void SettingsStore_OldJsonWithoutLanguageField_DefaultsToSystem()
    {
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, "{\"SampleIntervalSeconds\":5,\"Theme\":\"Dark\"}");

            var settings = SettingsStore.LoadFromPath(file);

            Assert.AreEqual("System", settings.Language, "旧 settings.json 缺 Language 字段时应默认 System");
            Assert.AreEqual("Dark", settings.Theme, "其余字段仍应正常反序列化");
            Assert.AreEqual(5, settings.SampleIntervalSeconds);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [TestMethod]
    public void SettingsStore_SaveLoad_RoundTripsLanguage_AndNormalizesInvalid()
    {
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "settings.json");

            Assert.IsTrue(SettingsStore.SaveToPath(new AppSettings { Language = L.EnUs }, dir, file));
            Assert.AreEqual(L.EnUs, SettingsStore.LoadFromPath(file).Language);

            Assert.IsTrue(SettingsStore.SaveToPath(new AppSettings { Language = "ZH-cn" }, dir, file));
            Assert.AreEqual(L.ZhCn, SettingsStore.LoadFromPath(file).Language, "加载时应规范为标准大小写");

            Assert.IsTrue(SettingsStore.SaveToPath(new AppSettings { Language = "klingon" }, dir, file));
            Assert.AreEqual("System", SettingsStore.LoadFromPath(file).Language, "非法语言必须规范化为 System");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // ===== 语言包完整性 =====

    [TestMethod]
    public void LanguagePacks_HaveIdenticalKeySets()
    {
        var zh = L.GetAllKeys(L.ZhCn).ToArray();
        var en = L.GetAllKeys(L.EnUs).ToArray();

        Assert.IsTrue(zh.Length > 0, "zh-CN 语言包不应为空(内嵌资源缺失或 JSON 损坏)");
        Assert.IsTrue(en.Length > 0, "en-US 语言包不应为空(内嵌资源缺失或 JSON 损坏)");
        CollectionAssert.AreEquivalent(zh, en, "zh-CN 与 en-US 的键集合必须 100% 一致");
    }

    [TestMethod]
    public void LanguagePacks_HaveIdenticalPlaceholderSets()
    {
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var en = L.LoadDictionaryForTesting(L.EnUs);

        foreach (var key in zh.Keys)
        {
            Assert.IsTrue(en.ContainsKey(key), $"en-US 语言包缺少键 {key}");
            CollectionAssert.AreEquivalent(
                ExtractPlaceholders(zh[key]),
                ExtractPlaceholders(en[key]),
                $"键 {key} 的占位符集合在两份语言包中必须一致");
        }
    }

    [TestMethod]
    public void EnglishPack_ContainsNoCjkCharacters()
    {
        var en = L.LoadDictionaryForTesting(L.EnUs);
        Assert.IsTrue(en.Count > 0, "en-US 语言包不应为空");

        foreach (var pair in en)
        {
            Assert.IsFalse(CjkRegex.IsMatch(pair.Key), $"en-US 键 {pair.Key} 含 CJK 字符");
            Assert.IsFalse(CjkRegex.IsMatch(pair.Value), $"en-US 键 {pair.Key} 的值含 CJK 字符:{pair.Value}");
        }
    }

    // ===== Get / Tr 回退 =====

    [TestMethod]
    public void Get_BeforeInitialization_DefaultsToChinese()
    {
        try
        {
            L.ResetForTesting();

            Assert.AreEqual(L.ZhCn, L.CurrentLanguage, "未初始化时默认语言应为 zh-CN");
            Assert.IsFalse(L.IsEnglish, "未初始化时不应判为英文");
            Assert.AreEqual(L.LoadDictionaryForTesting(L.ZhCn)["Common.Ok"], L.Get("Common.Ok"),
                "未初始化时应惰性加载 zh-CN 并返回中文");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Get_MissingKey_ReturnsMarker_WithoutThrowing()
    {
        try
        {
            L.ResetForTesting();

            Assert.AreEqual("[missing:No.Such.Key]", L.Get("No.Such.Key"));
            Assert.AreEqual("[missing:No.Such.Key]", L.Tr("No.Such.Key"), "Tr 必须与 Get 行为一致");
            Assert.AreEqual("[missing:]", L.Get(string.Empty));
            Assert.AreEqual("[missing:]", L.Get(null!), "null 键不得抛异常");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Get_ReturnsCurrentLanguageText()
    {
        try
        {
            var zh = L.LoadDictionaryForTesting(L.ZhCn);
            var en = L.LoadDictionaryForTesting(L.EnUs);
            Assert.AreNotEqual(zh["Common.Ok"], en["Common.Ok"], "种子键 Common.Ok 在两种语言下应不同");

            L.SetLanguageForTesting(L.EnUs);
            Assert.AreEqual(L.EnUs, L.CurrentLanguage);
            Assert.IsTrue(L.IsEnglish);
            Assert.AreEqual(en["Common.Ok"], L.Get("Common.Ok"), "en-US 模式应返回英文文本");

            L.SetLanguageForTesting(L.ZhCn);
            Assert.AreEqual(L.ZhCn, L.CurrentLanguage);
            Assert.IsFalse(L.IsEnglish);
            Assert.AreEqual(zh["Common.Ok"], L.Get("Common.Ok"), "zh-CN 模式应返回中文文本");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Initialize_ResolvesLanguage_AndLoadsChineseFallback()
    {
        try
        {
            L.Initialize(L.System, new CultureInfo("en-US"));
            Assert.AreEqual(L.EnUs, L.CurrentLanguage, "英文系统 + System 应解析为 en-US");
            Assert.AreEqual(L.LoadDictionaryForTesting(L.EnUs)["Common.Ok"], L.Get("Common.Ok"));

            L.Initialize(L.System, new CultureInfo("zh-TW"));
            Assert.AreEqual(L.ZhCn, L.CurrentLanguage, "繁体系统 + System 应归为 zh-CN");
            Assert.AreEqual(L.LoadDictionaryForTesting(L.ZhCn)["Common.Ok"], L.Get("Common.Ok"));

            L.Initialize(L.EnUs, new CultureInfo("zh-CN"));
            Assert.AreEqual(L.EnUs, L.CurrentLanguage, "显式设置应覆盖系统 UI 语言");

            // 回退字典始终是 zh-CN:两份语言包键集合一致时,回退不会改变可见结果,
            // 这里通过 zh-CN 模式断言回退字典确实被加载并可读。
            L.Initialize(L.System, new CultureInfo("zh-CN"));
            Assert.AreEqual(L.ZhCn, L.CurrentLanguage);
            Assert.IsTrue(L.GetAllKeys(L.ZhCn).Contains("Common.Ok"));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    // ===== Format =====

    [TestMethod]
    public void Format_FormatsTemplateWithArguments()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            Assert.AreEqual("1 item", L.Format(SingularKey, 1));
            Assert.AreEqual("3 items", L.Format(PluralKey, 3));

            L.SetLanguageForTesting(L.ZhCn);
            Assert.AreEqual("3 项", L.Format(PluralKey, 3));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Format_InvalidTemplateOrMissingArgs_FallsBackToRawTemplate()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var template = L.Get(SingularKey);

            // 模板含 {0} 但未传参:必须安全回退原模板而不是抛 FormatException。
            Assert.AreEqual(template, L.Format(SingularKey), "参数不足时应返回原模板");
            // args 显式为 null 同样不得抛异常。
            Assert.AreEqual(template, L.Format(SingularKey, null!), "args 为 null 时应返回原模板");
            // 缺失键 + 参数:返回缺失标记且不抛异常。
            Assert.AreEqual("[missing:No.Such.Key]", L.Format("No.Such.Key", 1));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    // ===== Plural =====

    [TestMethod]
    public void Plural_English_UsesSingularOnlyForAbsoluteOne()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.AreEqual("1 item", L.Plural(SingularKey, PluralKey, 1, 1));
            Assert.AreEqual("-1 item", L.Plural(SingularKey, PluralKey, -1, -1));
            Assert.AreEqual("0 items", L.Plural(SingularKey, PluralKey, 0, 0));
            Assert.AreEqual("2 items", L.Plural(SingularKey, PluralKey, 2, 2));
            Assert.AreEqual("100 items", L.Plural(SingularKey, PluralKey, 100, 100));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Plural_Chinese_AlwaysUsesSingularKey()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);

            Assert.AreEqual("1 项", L.Plural(SingularKey, PluralKey, 1, 1));
            Assert.AreEqual("0 项", L.Plural(SingularKey, PluralKey, 0, 0));
            Assert.AreEqual("100 项", L.Plural(SingularKey, PluralKey, 100, 100));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Plural_ExtremeCount_DoesNotThrow()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            // Math.Abs(long.MinValue) 会抛 OverflowException,Plural 必须自行兜底。
            var text = L.Plural(SingularKey, PluralKey, long.MinValue, long.MinValue);
            Assert.IsTrue(text.EndsWith("items", StringComparison.Ordinal),
                $"long.MinValue 应走复数且不抛异常,实际:{text}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    // ===== TrExtension / 根字体 =====

    [TestMethod]
    public void TrExtension_ProvideValue_ReturnsCurrentLanguageText()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            Assert.AreEqual(L.LoadDictionaryForTesting(L.ZhCn)["Common.Ok"],
                new TrExtension("Common.Ok").ProvideValue(null!));

            L.SetLanguageForTesting(L.EnUs);
            Assert.AreEqual(L.LoadDictionaryForTesting(L.EnUs)["Common.Ok"],
                new TrExtension("Common.Ok").ProvideValue(null!));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void TrExtension_EmptyKey_ReturnsEmptyString()
    {
        try
        {
            L.ResetForTesting();

            Assert.AreEqual(string.Empty, new TrExtension().ProvideValue(null!), "无参构造应返回空字符串");
            Assert.AreEqual(string.Empty, new TrExtension(string.Empty).ProvideValue(null!), "空 Key 应返回空字符串");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void RootFontFamilyName_MatchesCurrentLanguage()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            Assert.AreEqual("Microsoft YaHei UI, Segoe UI", L.RootFontFamilyName);

            L.SetLanguageForTesting(L.EnUs);
            Assert.AreEqual("Segoe UI, Microsoft YaHei UI", L.RootFontFamilyName);
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    // ===== Task 3:语言下拉 / 重启提示判定 / 布局松绑 =====

    [TestMethod]
    public void CreateLanguageOptions_ProvidesSystemZhCnEnUs_WithFixedEndonyms()
    {
        try
        {
            foreach (var lang in new[] { L.ZhCn, L.EnUs })
            {
                L.SetLanguageForTesting(lang);

                var options = L.CreateLanguageOptions();
                CollectionAssert.AreEqual(
                    new[] { L.System, L.ZhCn, L.EnUs },
                    options.Select(o => o.Key).ToArray(),
                    "语言下拉应按 System / zh-CN / en-US 顺序提供三项");

                Assert.AreEqual("简体中文", options.Single(o => o.Key == L.ZhCn).Label,
                    "zh-CN 必须固定自称 endonym,用户误切英文后仍能一眼认出并切回中文");
                Assert.AreEqual("English", options.Single(o => o.Key == L.EnUs).Label,
                    "en-US 必须固定自称 endonym");
                Assert.AreEqual(
                    L.LoadDictionaryForTesting(lang)["Language.System"],
                    options.Single(o => o.Key == L.System).Label,
                    "System 项文案应跟随当前语言");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void ShouldPromptRestartForLanguageChange_SameResolvedLanguage_DoesNotPrompt()
    {
        var zhSystem = new CultureInfo("zh-CN");
        var enSystem = new CultureInfo("en-US");

        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.System, L.ZhCn, L.ZhCn, zhSystem),
            "中文系统上 System ↔ zh-CN 解析结果相同,不应提示重启");
        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.ZhCn, L.System, L.ZhCn, zhSystem),
            "反向同理:解析结果相同不应提示");
        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.System, L.EnUs, L.EnUs, enSystem),
            "英文系统上 System ↔ en-US 解析结果相同,不应提示重启");
        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.EnUs, L.System, L.EnUs, enSystem),
            "反向同理:解析结果相同不应提示");
        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.ZhCn, L.ZhCn, L.ZhCn, zhSystem),
            "新旧设置与运行语言一致时不应提示");
        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.System, L.System, L.ZhCn, zhSystem),
            "System 未变(中文系统解析为 zh-CN)不应提示");
    }

    [TestMethod]
    public void ShouldPromptRestartForLanguageChange_ResolvedLanguageChanged_Prompts()
    {
        var zhSystem = new CultureInfo("zh-CN");

        Assert.IsTrue(L.ShouldPromptRestartForLanguageChange(L.System, L.EnUs, L.ZhCn, zhSystem),
            "System → en-US 改变了实际生效语言,应提示重启");
        Assert.IsTrue(L.ShouldPromptRestartForLanguageChange(L.ZhCn, L.EnUs, L.ZhCn, zhSystem),
            "zh-CN → en-US 改变了实际生效语言,应提示重启");
        Assert.IsTrue(L.ShouldPromptRestartForLanguageChange(L.ZhCn, L.System, L.EnUs, zhSystem),
            "中文系统上 System 解析为 zh-CN,当前运行 en-US 时应提示重启");
        Assert.IsTrue(L.ShouldPromptRestartForLanguageChange(L.ZhCn, L.EnUs, null, zhSystem),
            "currentLanguage 未知时以旧设置解析结果为基准,zh-CN → en-US 应提示");
        Assert.IsFalse(L.ShouldPromptRestartForLanguageChange(L.ZhCn, L.System, null, zhSystem),
            "currentLanguage 未知且新旧设置解析结果相同,不应提示");
        Assert.IsTrue(L.ShouldPromptRestartForLanguageChange(L.EnUs, L.EnUs, L.ZhCn, zhSystem),
            "设置未变但当前运行语言落后于设置时,重启后生效语言会变化,仍应提示");
    }

    [TestMethod]
    public void SettingsWindow_LanguageSelector_UsesLocalizedOptions_AndTabStyleIsNotPinnedToWidth120()
    {
        var xaml = File.ReadAllText(FindProjectFile(Path.Combine("Views", "SettingsWindow.xaml")));
        var code = File.ReadAllText(FindProjectFile(Path.Combine("Views", "SettingsWindow.xaml.cs")));

        Assert.IsTrue(xaml.Contains("x:Name=\"LanguageComboBox\""), "常规页应新增界面语言下拉");
        Assert.IsTrue(xaml.Contains("DisplayMemberPath=\"Label\"") && xaml.Contains("SelectedValuePath=\"Key\""),
            "语言下拉应使用 LocalizedOption 的 Key/Label 绑定");
        Assert.IsTrue(code.Contains("LanguageComboBox.ItemsSource = L.CreateLanguageOptions()"),
            "语言下拉选项应来自 L.CreateLanguageOptions()");
        Assert.IsTrue(code.Contains("_settings.Language = SettingsStore.NormalizeLanguage(LanguageComboBox.SelectedValue as string)"),
            "确定保存时应写回规范化后的语言设置");

        var styleStart = xaml.IndexOf("<Style x:Key=\"SettingsTabItemStyle\"", StringComparison.Ordinal);
        Assert.IsTrue(styleStart >= 0, "SettingsWindow.xaml 应包含 SettingsTabItemStyle");
        var styleEnd = xaml.IndexOf("</Window.Resources>", styleStart, StringComparison.Ordinal);
        Assert.IsTrue(styleEnd > styleStart, "应找到 SettingsTabItemStyle 所在资源段结尾");
        var style = xaml.Substring(styleStart, styleEnd - styleStart);

        Assert.IsFalse(style.Contains("Property=\"Width\" Value=\"120\""),
            "SettingsTabItemStyle 不应再写死 120 宽度(英文标题会被截断)");
        Assert.IsTrue(style.Contains("Property=\"MinWidth\" Value=\"156\""),
            "SettingsTabItemStyle 应给最小宽度,保持中文页签统一");
        Assert.IsTrue(style.Contains("Property=\"MaxWidth\" Value=\"220\""),
            "SettingsTabItemStyle 应用最大宽度夹住超长英文标题");
        Assert.IsTrue(style.Contains("TextWrapping\" Value=\"Wrap\""),
            "页签 Header 应允许换行");
    }

    [TestMethod]
    public void MainWindow_OverviewAnomalyActions_NoLongerUseUniformGridFourColumns()
    {
        var xaml = File.ReadAllText(FindProjectFile(Path.Combine("Views", "MainWindow.xaml")));

        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var cardStart = xaml.IndexOf("Text=\"{loc:Tr Overview.Anomaly.Title}\"", StringComparison.Ordinal);
        Assert.IsTrue(cardStart >= 0, "应找到概览当前异常卡");
        var actionsStart = xaml.IndexOf("Content=\"{loc:Tr Overview.Anomaly.Action.View}\"", cardStart, StringComparison.Ordinal);
        Assert.IsTrue(actionsStart > cardStart, "应找到异常操作按钮区域");
        Assert.AreEqual("当前异常", zh["Overview.Anomaly.Title"], "中文标题文案应保持不变");
        Assert.AreEqual("查看事件", zh["Overview.Anomaly.Action.View"], "中文按钮文案应保持不变");
        var actionsEnd = xaml.IndexOf("</WrapPanel>", actionsStart, StringComparison.Ordinal);
        Assert.IsTrue(actionsEnd > actionsStart, "异常操作按钮应放在可换行容器内");
        var card = xaml.Substring(cardStart, actionsEnd - cardStart);

        Assert.IsFalse(card.Contains("<UniformGrid"),
            "概览异常 4 个操作按钮不应再使用 UniformGrid 四等分(英文文案会被截断或挤成两行)");
        Assert.IsTrue(card.Contains("<WrapPanel"), "概览异常操作按钮应改为可换行容器");
        foreach (var handler in new[]
                 {
                     "OnNavigateClick", "OnAcknowledgeAnomalyClick",
                     "OnPauseAnomalyOneHourClick", "OnIgnoreAnomalyOnceClick"
                 })
        {
            Assert.IsTrue(card.Contains(handler), $"异常操作按钮应保留 {handler}");
        }
        Assert.IsTrue(card.Contains("MinWidth=\"96\""), "操作按钮应给最小宽度,避免英文文案被挤压");
    }

    [TestMethod]
    public void HistoryView_QueryButtons_AreNotPinnedToWidth78()
    {
        var xaml = File.ReadAllText(FindProjectFile(Path.Combine("Views", "HistoryView.xaml")));

        Assert.IsFalse(PinnedWidth78Regex.IsMatch(xaml), "查询按钮不应再写死 78 宽度");
        Assert.IsTrue(xaml.Contains("MinWidth=\"78\" Padding=\"14,5\""),
            "查询按钮应改为最小宽度 + 内容自适应,吸收英文文案膨胀");
    }

    [TestMethod]
    public void AppDetailWindow_CapsMaxHeight_AndMainContentScrolls()
    {
        var xaml = File.ReadAllText(FindProjectFile(Path.Combine("Views", "AppDetailWindow.xaml")));
        var code = File.ReadAllText(FindProjectFile(Path.Combine("Views", "AppDetailWindow.xaml.cs")));

        Assert.IsTrue(xaml.Contains("SizeToContent=\"Height\""), "详情窗应保留按内容高度");
        Assert.IsTrue(code.Contains("MaxHeight = SystemParameters.WorkArea.Height"),
            "详情窗应在构造中限制 MaxHeight,防止英文多换行顶出小屏幕底部");
        Assert.IsTrue(xaml.Contains("ScrollViewer.VerticalScrollBarVisibility=\"Auto\""),
            "详情窗内层主内容应可滚动");
    }

    [TestMethod]
    public void App_RestartPath_ReleasesAndDisposesMutexBeforeLaunchingNewInstance()
    {
        var code = File.ReadAllText(FindProjectFile("App.xaml.cs"));

        var trayDispose = code.IndexOf("_trayHost?.Dispose()", StringComparison.Ordinal);
        var release = code.IndexOf("_mutex?.ReleaseMutex()", StringComparison.Ordinal);
        var dispose = code.IndexOf("_mutex?.Dispose()", StringComparison.Ordinal);
        var launch = code.IndexOf("LaunchRestartInstance(Environment.ProcessPath)", StringComparison.Ordinal);

        Assert.IsTrue(trayDispose >= 0 && release >= 0 && dispose >= 0 && launch >= 0,
            "OnExit 应包含托盘释放、Mutex 释放与 Dispose 以及重启拉起");
        Assert.IsTrue(release > trayDispose, "Mutex 应在托盘释放之后解锁");
        Assert.IsTrue(dispose > release, "Mutex 句柄应在解锁之后 Dispose");
        Assert.IsTrue(launch > dispose, "新实例必须在 Mutex 释放并 Dispose 之后拉起,否则会被单实例检测拒绝");
        Assert.IsTrue(code.Contains("internal static void RequestRestart()"), "App 应暴露 RequestRestart 入口");
        Assert.IsTrue(code.Contains("RestartLauncherForTesting"), "重启拉起应保留测试 seam");
    }

    // ===== Task 7:全仓引用零漏键护栏 =====

    /// <summary>
    /// 扫描 src/DiskIoStats 下所有 XAML 的 {loc:Tr ...}(忽略注释,支持位置参数与 Key= 命名参数)
    /// 与 C# 中的 L.Get/L.Tr/L.Format/L.Plural 字面量键,断言每个引用键都同时存在于两份语言包。
    /// 防止后续新增 UI 文案时遗漏 zh-CN.json / en-US.json。
    /// </summary>
    [TestMethod]
    public void AllLocalizationKeysReferencedInSource_ExistInBothLanguagePacks()
    {
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var en = L.LoadDictionaryForTesting(L.EnUs);
        var projectDir = FindProjectDirectory();
        var missing = new List<string>();
        var xamlRefCount = 0;
        var codeRefCount = 0;

        foreach (var file in Directory.EnumerateFiles(projectDir, "*.xaml", SearchOption.AllDirectories))
        {
            if (IsBuildOutputPath(Path.GetRelativePath(projectDir, file))) continue;
            var text = XamlCommentRegex.Replace(File.ReadAllText(file), string.Empty);
            foreach (Match match in XamlLocTrRegex.Matches(text))
            {
                var key = NormalizeXamlTrKey(match.Groups[1].Value);
                if (key.Length == 0) continue;
                xamlRefCount++;
                RecordMissing(key, file, text, match.Index);
            }
        }

        foreach (var file in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildOutputPath(Path.GetRelativePath(projectDir, file))) continue;
            var text = File.ReadAllText(file);
            foreach (Match match in CodeGetRegex.Matches(text))
            {
                codeRefCount++;
                RecordMissing(match.Groups[1].Value, file, text, match.Index);
            }
            foreach (Match match in CodePluralRegex.Matches(text))
            {
                codeRefCount += 2;
                RecordMissing(match.Groups[1].Value, file, text, match.Index);
                RecordMissing(match.Groups[2].Value, file, text, match.Index);
            }
        }

        Assert.IsTrue(xamlRefCount > 0, "XAML 扫描未发现任何 {loc:Tr} 引用,护栏失效");
        Assert.IsTrue(codeRefCount > 0, "C# 扫描未发现任何 L.Get/Tr/Format/Plural 字面量引用,护栏失效");
        Assert.AreEqual(0, missing.Count,
            $"发现 {missing.Count} 处引用了未定义的语言键:\n{string.Join("\n", missing)}");

        void RecordMissing(string key, string file, string text, int index)
        {
            if (zh.ContainsKey(key) && en.ContainsKey(key)) return;
            var relative = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
            var line = 1;
            for (var i = 0; i < index && i < text.Length; i++)
            {
                if (text[i] == '\n') line++;
            }
            var which = !zh.ContainsKey(key) && !en.ContainsKey(key)
                ? "zh-CN 与 en-US"
                : !zh.ContainsKey(key) ? "zh-CN" : "en-US";
            missing.Add($"{relative}:{line}: {key} (missing in {which})");
        }
    }

    // ===== helpers =====

    private static string NormalizeXamlTrKey(string raw)
    {
        var arg = raw.Trim();
        var equalsIndex = arg.IndexOf('=');
        if (equalsIndex > 0 && arg.Substring(0, equalsIndex).Trim().Equals("Key", StringComparison.Ordinal))
        {
            arg = arg.Substring(equalsIndex + 1).Trim();
        }
        if (arg.Length >= 2 &&
            ((arg[0] == '\'' && arg[^1] == '\'') || (arg[0] == '"' && arg[^1] == '"')))
        {
            arg = arg.Substring(1, arg.Length - 2).Trim();
        }
        return arg;
    }

    private static bool IsBuildOutputPath(string relativePath)
    {
        foreach (var part in relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (part.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || part.Equals("obj", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string FindProjectDirectory()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "src", "DiskIoStats");
            if (Directory.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        throw new DirectoryNotFoundException("Cannot find src/DiskIoStats");
    }

    [TestMethod]
    public void LocalizedOption_ToString_ReturnsLabelOnly()
    {
        var option = new DiskIoStats.Models.LocalizedOption("All", "All Apps");
        Assert.AreEqual("All Apps", option.ToString());
        StringAssert.DoesNotMatch(option.ToString(), new Regex(@"Key\s*="));
    }

    [TestMethod]
    public void ControlsXaml_ComboBoxContentSite_BindsItemTemplateSelector()
    {
        var controlsXaml = File.ReadAllText(FindProjectFile(Path.Combine("Themes", "Controls.xaml")));
        var marker = controlsXaml.IndexOf("x:Name=\"ContentSite\"", StringComparison.Ordinal);
        Assert.IsTrue(marker >= 0, "Controls.xaml 应包含 ComboBox 的 ContentSite ContentPresenter");

        var end = controlsXaml.IndexOf("/>", marker, StringComparison.Ordinal);
        Assert.IsTrue(end > marker, "应找到 ContentSite 结束标记");

        var contentSite = controlsXaml.Substring(marker, end - marker);
        Assert.IsTrue(
            contentSite.Contains("ContentTemplateSelector=\"{TemplateBinding ItemTemplateSelector}\"", StringComparison.Ordinal),
            "ContentSite 必须绑定 ItemTemplateSelector,否则 DisplayMemberPath 在自定义 ComboBox 模板收起态会退回 record.ToString()");
    }

    [TestMethod]
    public void ComboBoxCustomTemplate_RendersDisplayMemberPathLabel_NotRecordSyntax()
    {
        Exception? threadError = null;
        string? rendered = null;
        var thread = new Thread(() =>
        {
            try
            {
                const string xaml = """
                    <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                            Width="280" Height="100" ShowInTaskbar="False" WindowStyle="None" Left="-10000" Top="-10000">
                      <Window.Resources>
                        <Style TargetType="ComboBox">
                          <Setter Property="Template">
                            <Setter.Value>
                              <ControlTemplate TargetType="ComboBox">
                                <ContentPresenter x:Name="ContentSite"
                                                  Content="{TemplateBinding SelectionBoxItem}"
                                                  ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"
                                                  ContentTemplateSelector="{TemplateBinding ItemTemplateSelector}"
                                                  ContentStringFormat="{TemplateBinding SelectionBoxItemStringFormat}"/>
                              </ControlTemplate>
                            </Setter.Value>
                          </Setter>
                        </Style>
                      </Window.Resources>
                      <ComboBox x:Name="CB" DisplayMemberPath="Label" SelectedValuePath="Key" Width="200" Height="32"/>
                    </Window>
                    """;
                using var reader = System.Xml.XmlReader.Create(new StringReader(xaml));
                var window = (System.Windows.Window)System.Windows.Markup.XamlReader.Load(reader);
                var cb = (System.Windows.Controls.ComboBox)window.FindName("CB");
                cb.ItemsSource = new[] { new DiskIoStats.Models.LocalizedOption("System", "Follow system") };
                cb.SelectedValue = "System";
                window.Show();
                window.UpdateLayout();
                rendered = FindFirstTextBlockText(cb);
                window.Close();
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadError is not null) Assert.Fail(threadError.ToString());
        Assert.AreEqual("Follow system", rendered);
    }

    private static string? FindFirstTextBlockText(System.Windows.DependencyObject root)
    {
        var queue = new Queue<System.Windows.DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is System.Windows.Controls.TextBlock tb) return tb.Text;
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
            {
                queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(current, i));
            }
        }
        return null;
    }

    private static string FindProjectFile(string relativePath)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "src", "DiskIoStats", relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        throw new FileNotFoundException($"Cannot find {relativePath}");
    }

    private static string[] ExtractPlaceholders(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        return PlaceholderRegex.Matches(text)
            .Cast<Match>()
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "localization", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言结果
        }
    }
}
