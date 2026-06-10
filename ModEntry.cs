using dc.en;
using dc.ui;
using HattoriKatanaBoost.Features;
using ModCore.Events.Interfaces.Game.Hero;
using HaxeProxy.Runtime;
using ModCore.Menu;
using ModCore.Mods;
using ModCore.Utilities;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Game = ModCore.Modules.Game;
using Options = dc.ui.Options;

namespace HattoriKatanaBoost;

// 服部的武士刀增强 MOD。
// 目标：
// 1. 只增强原版 Katana 这一把武器。
// 2. 普攻初始速度更快。
// 3. 单独右键开启弹反窗口；左键后接右键保留瞬发冲刺斩。
public sealed class ModEntry(ModInfo info) : ModBase(info), IModMenu, IOnHeroInit, IOnHeroUpdate
{
    // 调试日志路径，初始化后指向 coremod/mods/HattoriKatanaBoost/moddbg.log。
    private static string? _debugLogPath;

    // 用户配置文件路径，位于 coremod/mods/HattoriKatanaBoost/config.json。
    private static string? _configPath;

    // 上一次读到的配置文件修改时间，用来支持手动编辑 config.json 后热加载。
    private static DateTime _configLastWriteTimeUtc;

    // 配置热加载计时器，避免每帧读文件。
    private static double _configReloadTimer;

    // 总开关。false 时不改攻击链、不响应右键。
    private static bool _enabled = true;

    // 单独右键弹反开关。false 时单独按右键不会开启弹反窗口。
    private static bool _rightClickParry = true;

    // 左键后接右键瞬发冲刺斩开关。false 时不改 Katana 的右键蓄力判定。
    private static bool _rightClickInstantDash = true;

    // 开局是否在玩家脚边生成一把金色满词条随机武士刀。
    private static bool _startupPerfectKatana;

    // 配置文件热加载间隔。
    private const double ConfigReloadIntervalSeconds = 1.0;

    // Katana 增强功能主体。
    private readonly KatanaBoostFeature _katanaBoost = new();

    public override void Initialize()
    {
        _debugLogPath = Info.ModRoot?.GetFilePath("moddbg.log");
        _configPath = Info.ModRoot?.GetFilePath("config.json");
        DebugLog("Initialize HattoriKatanaBoost.");

        ReloadConfigIfChanged(force: true);
        _katanaBoost.Initialize();
        Logger.Information("HattoriKatanaBoost initialized.");
    }

    // ModCore 菜单里显示的入口名称。
    public string GetName()
    {
        return Localize("服部的武士刀增强", "Hattori's Katana Boost");
    }

    // ModCore 菜单入口下方的小字。
    public string? GetSubText()
    {
        return _enabled
            ? Localize("已启用", "Enabled")
            : Localize("已关闭", "Disabled");
    }

    // 构建 Mod 设置菜单。
    public void BuildMenu(Options options)
    {
        options.title.set_text(Localize("服部的武士刀增强", "Hattori's Katana Boost").AsHaxeString());
        options.createScroller(1);
        var flow = options.scrollerFlow;

        // 使用原版 Toggle 控件。这个控件表现为方框/勾选项，比“启用/关闭”两行单选更适合布尔开关。
        options.addToggleWidget(Localize("启用 MOD", "Enable Mod").AsHaxeString(),
            Localize("启用攻速和右键动作。", "Enable attack speed and right-click actions.").AsHaxeString(), () =>
        {
            SetEnabled(!_enabled, "menu toggle enabled");
            SaveConfig();
            return _enabled;
        }, Ref<bool>.In(_enabled), flow);

        // 单独右键弹反。这个选项只控制防御窗口，不再影响冲刺斩。
        options.addToggleWidget(Localize("右键弹反", "Right-click Parry").AsHaxeString(),
            Localize("单独按右键开启短暂弹反窗口；成功时抵消伤害、清理部分投掷物和延迟毒伤。此开关不影响右键瞬发冲刺斩。", "Right click alone opens a brief parry window. A successful parry blocks damage, clears some projectiles and delayed poison. This option does not affect the instant dash slash.").AsHaxeString(), () =>
        {
            SetRightClickParry(!_rightClickParry, "menu toggle parry");
            SaveConfig();
            return _rightClickParry;
        }, Ref<bool>.In(_rightClickParry), flow);

        // 左键后接右键瞬发冲刺斩。这个选项关闭后，Katana 恢复原版左键长按蓄力释放冲刺斩。
        options.addToggleWidget(Localize("右键瞬发冲刺斩", "Right-click Instant Dash Slash").AsHaxeString(),
            Localize("左键普攻后接右键，瞬发武士刀冲刺斩；关闭后恢复左键长按蓄力。", "After a left-click attack, right click instantly releases the katana dash slash; disabling this restores the original left-hold charge.").AsHaxeString(), () =>
        {
            SetRightClickInstantDash(!_rightClickInstantDash, "menu toggle instant dash");
            SaveConfig();
            return _rightClickInstantDash;
        }, Ref<bool>.In(_rightClickInstantDash), flow);

        // 开局测试武器。关闭时完全不生成，不影响自然掉落的 Katana。
        options.addToggleWidget(Localize("开局完美武士刀", "Startup Perfect Katana").AsHaxeString(),
            Localize("开局在玩家位置生成一把金色品质、满随机词条的武士刀。", "Spawn a legendary Katana with full random affixes at the player's position on start.").AsHaxeString(), () =>
        {
            SetStartupPerfectKatana(!_startupPerfectKatana, "menu toggle startup perfect katana");
            SaveConfig();
            return _startupPerfectKatana;
        }, Ref<bool>.In(_startupPerfectKatana), flow);

        options.addSimpleWidget(Localize("配置文件", "Config File").AsHaxeString(),
            SafeToString(_configPath).AsHaxeString(), () => { }, Ref<int>.In(0), flow);
    }

    // 玩家初始化时，重置“开局生成一次”的运行状态。
    void IOnHeroInit.OnHeroInit()
    {
        _katanaBoost.OnHeroInit();
    }

    // 每帧检测右键，并扫描玩家身上/附近的 Katana 调整攻击参数。
    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        _configReloadTimer -= dt;
        if (_configReloadTimer <= 0)
        {
            _configReloadTimer = ConfigReloadIntervalSeconds;
            ReloadConfigIfChanged(force: false);
        }

        if (!_enabled) return;

        var hero = Game.Instance.HeroInstance;
        if (hero == null) return;

        _katanaBoost.OnHeroUpdate(hero, dt);
    }

    // 当前功能是否启用。Feature 的 Hook 会通过这个方法判断是否放行增强逻辑。
    internal static bool IsEnabled()
    {
        return _enabled;
    }

    // 当前是否启用单独右键弹反。
    internal static bool IsRightClickParryEnabled()
    {
        return _enabled && _rightClickParry;
    }

    // 当前是否启用“左键后接右键瞬发冲刺斩”。
    internal static bool IsRightClickInstantDashEnabled()
    {
        return _enabled && _rightClickInstantDash;
    }

    // 当前是否允许开局生成金色满词条武士刀。
    internal static bool IsStartupPerfectKatanaEnabled()
    {
        return _enabled && _startupPerfectKatana;
    }

    // 设置启用状态。
    private static void SetEnabled(bool enabled, string reason)
    {
        if (_enabled == enabled)
        {
            DebugLog($"Enabled unchanged: enabled={_enabled}, reason={reason}");
            return;
        }

        _enabled = enabled;
        DebugLog($"Enabled changed: enabled={_enabled}, reason={reason}");
    }

    // 设置单独右键弹反开关。
    private static void SetRightClickParry(bool enabled, string reason)
    {
        if (_rightClickParry == enabled)
        {
            DebugLog($"RightClickParry unchanged: enabled={_rightClickParry}, reason={reason}");
            return;
        }

        _rightClickParry = enabled;
        DebugLog($"RightClickParry changed: enabled={_rightClickParry}, reason={reason}");
    }

    // 设置左键后接右键瞬发冲刺斩开关。
    private static void SetRightClickInstantDash(bool enabled, string reason)
    {
        if (_rightClickInstantDash == enabled)
        {
            DebugLog($"RightClickInstantDash unchanged: enabled={_rightClickInstantDash}, reason={reason}");
            return;
        }

        _rightClickInstantDash = enabled;
        DebugLog($"RightClickInstantDash changed: enabled={_rightClickInstantDash}, reason={reason}");
    }

    // 设置开局完美武士刀开关。
    private static void SetStartupPerfectKatana(bool enabled, string reason)
    {
        if (_startupPerfectKatana == enabled)
        {
            DebugLog($"StartupPerfectKatana unchanged: enabled={_startupPerfectKatana}, reason={reason}");
            return;
        }

        _startupPerfectKatana = enabled;
        DebugLog($"StartupPerfectKatana changed: enabled={_startupPerfectKatana}, reason={reason}");
    }

    // 读取 config.json。
    private static void ReloadConfigIfChanged(bool force)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_configPath)) return;

            if (!File.Exists(_configPath))
            {
                SaveConfig();
                _configLastWriteTimeUtc = File.GetLastWriteTimeUtc(_configPath);
                DebugLog("Config not found; created default config.");
                return;
            }

            var lastWriteTimeUtc = File.GetLastWriteTimeUtc(_configPath);
            if (!force && lastWriteTimeUtc == _configLastWriteTimeUtc) return;

            var json = File.ReadAllText(_configPath);
            var config = JsonSerializer.Deserialize<HattoriKatanaBoostConfig>(json);
            if (config == null)
            {
                DebugLog("Config reload skipped: deserialized config is null.");
                return;
            }

            SetEnabled(config.Enabled, "config reload");
            SetRightClickParry(config.GetRightClickParry(), "config reload");
            SetRightClickInstantDash(config.GetRightClickInstantDash(), "config reload");
            SetStartupPerfectKatana(config.StartupPerfectKatana, "config reload");
            _configLastWriteTimeUtc = lastWriteTimeUtc;
            DebugLog($"Config loaded: Enabled={_enabled}, RightClickParry={_rightClickParry}, RightClickInstantDash={_rightClickInstantDash}, StartupPerfectKatana={_startupPerfectKatana}");
        }
        catch (Exception ex)
        {
            DebugLog($"Config reload failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 保存当前配置到 config.json。
    private static void SaveConfig()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_configPath)) return;

            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var config = new HattoriKatanaBoostConfig
            {
                Enabled = _enabled,
                RightClickParry = _rightClickParry,
                RightClickInstantDash = _rightClickInstantDash,
                StartupPerfectKatana = _startupPerfectKatana,
            };

            var json = JsonSerializer.Serialize(config, new JsonSerializerOptions
            {
                WriteIndented = true,
            });

            File.WriteAllText(_configPath, json);
            _configLastWriteTimeUtc = File.GetLastWriteTimeUtc(_configPath);
            DebugLog($"Config saved: Enabled={_enabled}, RightClickParry={_rightClickParry}, RightClickInstantDash={_rightClickInstantDash}, StartupPerfectKatana={_startupPerfectKatana}");
        }
        catch (Exception ex)
        {
            DebugLog($"Config save failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 简单双语。当前只能可靠区分中文环境和非中文环境。
    private static string Localize(string zh, string en)
    {
        try
        {
            var culture = System.Globalization.CultureInfo.CurrentUICulture.Name;
            return culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? zh : en;
        }
        catch
        {
            return zh;
        }
    }

    // 安全字符串转换。游戏代理对象偶尔 ToString 会抛异常，日志不能被它拖崩。
    internal static string SafeToString(object? value)
    {
        try
        {
            return value?.ToString() ?? "null";
        }
        catch
        {
            return "unknown";
        }
    }

    // 写入本 MOD 的调试日志。日志失败时直接吞掉，避免影响游戏。
    internal static void DebugLog(string message, [CallerMemberName] string caller = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_debugLogPath)) return;

            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{caller}] {message}{Environment.NewLine}";
            File.AppendAllText(_debugLogPath, line);
        }
        catch
        {
            // 忽略日志失败。
        }
    }
}

// HattoriKatanaBoost 的用户配置文件结构。
internal sealed class HattoriKatanaBoostConfig
{
    // 总开关：true 启用增强，false 完全关闭增强逻辑。
    public bool Enabled { get; set; } = true;

    // 单独右键弹反开关：true 时单独按右键开启弹反窗口。
    public bool RightClickParry { get; set; } = true;

    // 左键后接右键瞬发冲刺斩开关：true 时左键普攻后接右键可以瞬发冲刺斩。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RightClickInstantDash { get; set; } = true;

    // 开局是否生成一把金色品质、满随机词条的 Katana。
    public bool StartupPerfectKatana { get; set; }

    // 获取最终右键弹反配置。弹反现在只看 RightClickParry，不再被冲刺斩配置覆盖。
    public bool GetRightClickParry()
    {
        return RightClickParry;
    }

    // 获取最终右键瞬发冲刺斩配置。旧配置没有这个字段时默认保持启用，避免用户升级后手感突然变回原版。
    public bool GetRightClickInstantDash()
    {
        return RightClickInstantDash ?? true;
    }

}
