using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.tool;
using dc.tool.atk;
using dc.tool.atk.atkTargets;
using dc.tool.weap;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using ModCore.Modules;
using ModCore.Utilities;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetMath = System.Math;
using BackShieldMob = dc.en.mob.BackShield;
using ShieldMob = dc.en.mob.Shield;

namespace HattoriKatanaBoost.Features;

// Katana 专属增强。
// 静态 CDB diff 当然也能改数值，但这把武器有“长按蓄力释放冲刺斩”的特殊逻辑；
// 因此这里用运行时 Hook 修改武器对象和输入判定，调试起来更可控。
internal sealed class KatanaBoostFeature
{
    // 原版服部的武士刀在 CDB 里的物品 id。
    private const string KatanaItemId = "Katana";

    // 金色品质词条 id。给单独生成的开局测试武器使用，不再批量修改自然掉落的 Katana。
    private const string LegendaryAffix = "Legendary";

    // 开局完美武士刀的物品等级。20 足够高，方便测试手感和词条组合。
    private const int StartupPerfectKatanaItemLevel = 20;

    // “满词条”的随机词条数量。Legendary 额外固定添加，这里只统计随机词条。
    private const int StartupPerfectKatanaRandomAffixCount = 6;

    // 开局后允许生成测试武器的窗口，超时后不再尝试，避免切图后误生成。
    private const double StartupPerfectKatanaWindowSeconds = 12.0;

    // 鼠标左键的 Win32 虚拟键码。
    private const int VK_LBUTTON = 0x01;

    // 鼠标右键的 Win32 虚拟键码。
    private const int VK_RBUTTON = 0x02;

    // 普攻时间缩放：0.70 表示普攻前后摇、冷却等时间缩到 70%，体感约快 43%。
    private const double NormalStrikeTimeMultiplier = 0.70;

    // 普攻动画速度额外提高。
    private const double NormalStrikeAnimMultiplier = 1.25;

    // 冲刺斩距离和判定范围增强。
    // 原版 range=6、duration=0.5；右键瞬发启用时只加长距离，不缩短原版冲刺持续时间。
    private const double DashRange = 12.0;
    private const double DashAreaWidth = 18.0;
    private const double DashDuration = 0.5;

    // 关闭右键瞬发时恢复第 4 段蓄力技能的原版关键参数。
    private const double OriginalDashRange = 6.0;
    private const double OriginalDashAreaWidth = 11.5;
    private const double OriginalDashCharge = 0.5;
    private const double OriginalDashFullCharge = 0.7;
    private const double OriginalDashDuration = 0.5;
    private const int OriginalDashDynamicCharge = 3;

    // 弹反有效窗口。点下右键后的这段时间内，如果玩家受到攻击，就抵消这次伤害。
    private const double ParryWindowSeconds = 0.32;

    // 右键弹反的最小间隔，避免按住/连点右键形成永久无敌。
    private const double ParryCooldownSeconds = 0.10;

    // 盾兵冲撞被步进层弹反后，后续几帧可能还会继续触发伤害/击退。
    // 这里给同一个盾兵一个短暂压制时间，把它后续的触碰和伤害入口一起吃掉。
    private const double ShieldParrySuppressSeconds = 0.80;

    // 弹反飞行道具后，部分毒/燃烧等状态可能会在伤害被挡掉后的下一帧补到主角身上。
    // 这里先只拦截用户反馈的 Poison，窗口略长于弹反窗口，覆盖延迟状态结算。
    private const double ParriedAffectSuppressSeconds = 1.00;

    // 飞行道具被弹反后保留一小段连续弹反窗口。
    // 高射速飞镖常常一组连续命中，第一发不应把整个窗口吃光。
    private const double ProjectileChainParryWindowSeconds = 0.14;

    // 弹反成功后，在玩家附近清扫投掷物的格子范围。
    // 部分敌人飞镖的 AttackData.source 会指向发射者，而不是飞镖实体本身；
    // 这时只能从关卡实体列表里找贴近玩家的投掷物做销毁兜底。
    private const int ParryProjectileSweepCx = 5;
    private const int ParryProjectileSweepCy = 3;

    // 盾兵冲撞这类身体碰撞技能可能不稳定经过 AttackData。
    // 弹反窗口内只扫描玩家贴身范围，避免把普通远处敌人也弹反掉。
    private const int ParryChargeSweepCx = 3;
    private const int ParryChargeSweepCy = 2;

    // 盾兵冲撞在 AI/步进层兜底时使用更近的范围。
    // 这样只有“已经撞到或即将撞到主角”的盾兵会被弹反，不会远距离误消耗窗口。
    private const int ParryShieldStepSweepCx = 2;
    private const int ParryShieldStepSweepCy = 2;

    // 左键后允许接右键瞬发的时间。保留旧版右键冲刺逻辑，方便以后切回。
    private const double RightDashComboWindowSeconds = 1.25;

    // 右键已经按下但 Katana 还在左键普攻动作中时，最多排队等待这么久。
    private const double RightDashPendingWindowSeconds = 0.85;

    // 开局完美武士刀的随机词条池。全部来自原版 CDB 真实 affix id。
    private static readonly string[] StartupKatanaAffixPool =
    [
        "CounterBullet",
        "SuperCrit",
        "BleedOnHit",
        "PoisonOnHit",
        "FireOnHit",
        "BackDamage",
        "FullLifeDamage",
        "BleedDamage",
        "PoisonDamageWeap",
        "StunDamage",
        "DeathFreeze",
        "DeathExplosion",
        "DeathFire",
        "Pierce",
        "SuperPierce",
        "RunSpeedOnCrit",
        "RunSpeedOnKill",
        "PoisonCloudOnHit",
        "FireBullet",
        "PoisonBullet",
        "MoreDamage",
        "HeavyDamageRare",
    ];

    // 每局随机使用同一个 Random，避免同一帧 new Random 得到相同序列。
    private static readonly Random Random = new();

    // 左键上一帧是否按下，用于只在“刚按下左键”时开启右键窗口。
    private bool _lastLeftMouseDown;

    // 右键上一帧是否按下，用于“点一下只触发一次”。
    private bool _lastRightMouseDown;

    // 左键之后的右键瞬发窗口剩余时间。
    private double _rightDashComboTimer;

    // 右键派生已经输入，正在等待 Katana 从左键普攻动作中恢复。
    private bool _rightDashPending;

    // 右键派生排队等待的剩余时间。
    private double _rightDashPendingTimer;

    // 当前是否已经由左键普攻开启了右键瞬发许可。
    private static bool _rightDashArmed;

    // 当前右键弹反窗口剩余时间。
    private static double _parryWindowTimer;

    // 弹反成功后短暂禁止给英雄补毒状态的剩余时间。
    private static double _parriedAffectSuppressTimer;

    // 右键弹反冷却剩余时间。
    private double _parryCooldownTimer;

    // 执行瞬发冲刺斩期间，临时允许 Katana 的原版“武器键按下”检查读到右键。
    private static bool _allowRightMouseAsWeaponButton;

    // 最近一帧更新过的英雄对象。
    // 盾兵 fixedUpdate/onStep 自身没有 target 参数，所以这里缓存主角引用给盾兵专用兜底使用。
    private static Hero? _lastHero;

    // 已经按对象身份写过“已无变化”日志的 Katana。避免每帧刷屏，把真正的问题日志淹没。
    private static readonly HashSet<int> LoggedUnchangedItemKeys = [];

    // 已经被武士刀弹反判定吃掉的 AttackData。让 AttackData.isBlocked 后续查询时也返回 true，更接近盾牌格挡结果。
    private static readonly HashSet<int> ParriedAttackKeys = [];

    // 已经在盾兵步进层被弹反的 Mob。
    // value 是剩余压制时间，避免盾兵冲撞被打断后下一帧仍然补一次接触伤害。
    private static readonly Dictionary<int, double> SuppressedShieldMobTimers = [];

    // Katana 的基础普攻数据只改一次。
    // 这些字段来自 CDB 武器数据，实际运行中可能被多个 Katana 物品共享；如果每把都缩放一次会越改越快。
    private static bool _katanaNormalStrikesTuned;

    // 第 4 段蓄力技能当前已经写入的基础参数模式。
    private static string? _dashStrikeAppliedMode;

    // 当前英雄生命周期内是否已经生成过开局测试武器。
    private bool _startupPerfectKatanaDropped;

    // 开局生成窗口剩余时间。
    private double _startupPerfectKatanaWindowLeft = StartupPerfectKatanaWindowSeconds;

    // 注册 Hook。
    public void Initialize()
    {
        // Weapon.create：游戏把 InventItem 创建成实际 Weapon 对象时触发。
        // 这里修改 strikeChain，保证装备/切武器时都能生效。
        HashlinkHooks.Instance.CreateHook("tool.$Weapon", "create", HookWeaponCreate).Enable();

        // Katana.isWeaponButtonDown：原版用它判断“武器键是否仍按着”来处理长按蓄力。
        // 仅在右键瞬发选项启用时改成右键；关闭时完全放回原版左键判定。
        Hook_Katana.isWeaponButtonDown += HookKatanaIsWeaponButtonDown;

        // Hero.canReceiveAttack：伤害正式结算前的入口。弹反窗口内直接返回 false，抵消这次攻击。
        Hook_Hero.canReceiveAttack += HookHeroCanReceiveAttack;

        // Hero.onDamage：兜底入口。如果某些攻击绕过 canReceiveAttack，就把基础伤害改成 0 并跳过原伤害逻辑。
        Hook_Hero.onDamage += HookHeroOnDamage;

        // Hero.setAffectS：状态效果入口。用于挡掉弹反后延迟挂上的毒状态。
        Hook_Hero.setAffectS += HookHeroSetAffectS;

        // AttackData.isBlocked：把武士刀弹反成功的攻击标记成“被格挡”，让后续系统更像在处理盾牌弹反。
        Hook_AttackData.isBlocked += HookAttackDataIsBlocked;

        // HeroAttackTarget 是“攻击打到英雄这个目标”时的目标计算层，比 Hero.onDamage 更早，能覆盖更多弹幕/魔法/投掷物。
        Hook_HeroAttackTarget.preAttack += HookHeroAttackTargetPreAttack;
        Hook_HeroAttackTarget.updateHitResult += HookHeroAttackTargetUpdateHitResult;

        // 更底层的 AttackTargetImpl 兜底：如果某次攻击已经被武士刀弹反，禁止继续 applyHit 到英雄身上。
        Hook_AttackTargetImpl.applyHit += HookAttackTargetApplyHit;
        Hook_AttackTargetImpl.updateHitResult += HookAttackTargetUpdateHitResult;

        // 弹幕/投掷物有些不会走 HeroAttackTarget，而是先走自己的触碰逻辑；这里直接在触碰英雄前弹反。
        Hook_Bullet.beforeHit += HookBulletBeforeHit;
        Hook_Bullet.onTouchValidTarget += HookBulletOnTouchValidTarget;
        Hook_Grenade.canTouch += HookGrenadeCanTouch;
        Hook_Grenade.onTouch += HookGrenadeOnTouch;
        Hook_AnathemaProjectile.onTouchValidEntity += HookAnathemaProjectileOnTouchValidEntity;
        Hook_ThrowingAxeEntity.onTouchValidEntity += HookThrowingAxeEntityOnTouchValidEntity;

        // 盾兵冲撞/身体碰撞类攻击可能不走 AttackData，而是 Mob 触碰英雄后直接 contactAttack。
        // 这里在 Mob 接触层拦截，确保右键弹反可以吃掉这类冲撞。
        Hook_Mob.onTouch += HookMobOnTouch;
        Hook_Mob.contactAttack += HookMobContactAttack;

        // 盾兵有自己的 contactAttack/ccRepel 覆盖实现，不一定会回到 Hook_Mob。
        // 这里直接挂盾兵专用入口，专门处理“盾兵撞到主角”这个问题。
        dc.en.mob.Hook_Shield.contactAttack += HookShieldContactAttack;
        dc.en.mob.Hook_Shield.ccRepel += HookShieldCcRepel;
        dc.en.mob.Hook_Shield.behaviourAi += HookShieldBehaviourAi;
        dc.en.mob.Hook_Shield.fixedUpdate += HookShieldFixedUpdate;
        dc.en.mob.Hook_Shield.onStep += HookShieldOnStep;
        dc.en.mob.Hook_BackShield.contactAttack += HookBackShieldContactAttack;
        dc.en.mob.Hook_BackShield.ccRepel += HookBackShieldCcRepel;
        dc.en.mob.Hook_BackShield.behaviourAi += HookBackShieldBehaviourAi;

        ModEntry.DebugLog("KatanaBoostFeature initialized: weapon id=Katana, right mouse parry enabled.");
    }

    // 玩家初始化时，允许新的开局再次生成测试武器。
    public void OnHeroInit()
    {
        _startupPerfectKatanaDropped = false;
        _startupPerfectKatanaWindowLeft = StartupPerfectKatanaWindowSeconds;
        ModEntry.DebugLog("KatanaBoostFeature hero init: reset startup perfect Katana state.");
    }

    // 每帧处理右键触发和物品扫描。
    public void OnHeroUpdate(Hero hero, double dt)
    {
        if (!ModEntry.IsEnabled()) return;

        _lastHero = hero;
        _parriedAffectSuppressTimer = DotNetMath.Max(0, _parriedAffectSuppressTimer - dt);
        UpdateSuppressedShieldMobs(dt);

        TuneKatanaItemsOwnedByHero(hero);
        TuneFocusedKatanaDrop(hero);
        TryDropStartupPerfectKatana(hero, dt);
        if (ModEntry.IsRightClickParryEnabled() || ModEntry.IsRightClickInstantDashEnabled())
        {
            UpdateRightMouseParry(hero, dt);
        }
        else
        {
            ResetRightDashComboState();
        }
    }

    // Weapon.create 的 Hook：创建 Katana 武器时立即增强。
    private static Weapon HookWeaponCreate(Hook__Weapon.orig_create orig, Hero hero, InventItem item)
    {
        if (ModEntry.IsEnabled())
        {
            TryTuneKatanaItem(item, "Weapon.create");
        }

        return orig(hero, item);
    }

    // Katana 长按判定改成右键。
    // 平时返回 false，不让单独右键误触发原版蓄力；只有左键+右键瞬发时临时放行。
    private static bool HookKatanaIsWeaponButtonDown(Hook_Katana.orig_isWeaponButtonDown orig, Katana self)
    {
        if (!ModEntry.IsRightClickInstantDashEnabled())
        {
            return orig(self);
        }

        return _allowRightMouseAsWeaponButton;
    }

    // 右键动作：
    // 1. 左键普攻后的窗口内按右键，保留之前已经调通的瞬发冲刺斩。
    // 2. 没有左键派生窗口时单独按右键，开启弹反窗口。
    private void UpdateRightMouseParry(Hero hero, double dt)
    {
        var parryEnabled = ModEntry.IsRightClickParryEnabled();
        var instantDashEnabled = ModEntry.IsRightClickInstantDashEnabled();

        _parryWindowTimer = DotNetMath.Max(0, _parryWindowTimer - dt);
        _parryCooldownTimer = DotNetMath.Max(0, _parryCooldownTimer - dt);

        var leftMouseDown = IsLeftMouseDown();
        var leftPressedThisFrame = leftMouseDown && !_lastLeftMouseDown;
        _lastLeftMouseDown = leftMouseDown;

        var rightMouseDown = IsRightMouseDown();
        var pressedThisFrame = rightMouseDown && !_lastRightMouseDown;
        _lastRightMouseDown = rightMouseDown;

        // 右键能力只对装备中的 Katana 生效，避免 MOD 开着时其他武器也响应这套输入。
        var katana = FindMainKatana(hero);
        if (katana == null)
        {
            ResetRightDashComboState();
            return;
        }

        if (instantDashEnabled && leftPressedThisFrame)
        {
            _rightDashArmed = true;
            _rightDashComboTimer = RightDashComboWindowSeconds;
            ModEntry.DebugLog("Katana right-click dash armed by left click.");
        }

        if (instantDashEnabled && _rightDashArmed)
        {
            _rightDashComboTimer -= dt;
            if (_rightDashComboTimer <= 0)
            {
                _rightDashArmed = false;
                ModEntry.DebugLog("Katana right-click dash arm expired.");
            }
        }
        else if (!instantDashEnabled)
        {
            _rightDashArmed = false;
            _rightDashComboTimer = 0;
            _rightDashPending = false;
            _rightDashPendingTimer = 0;
            _allowRightMouseAsWeaponButton = false;
        }

        if (instantDashEnabled && pressedThisFrame && _rightDashArmed)
        {
            _rightDashPending = true;
            _rightDashPendingTimer = RightDashPendingWindowSeconds;
            _rightDashArmed = false;
            _rightDashComboTimer = 0;
            _parryWindowTimer = 0;
            ModEntry.DebugLog("Katana right-click dash queued after left click.");
        }

        if (instantDashEnabled && _rightDashPending)
        {
            UpdatePendingRightDash(katana, dt);
            return;
        }

        if (!parryEnabled || !pressedThisFrame || _parryCooldownTimer > 0) return;

        _parryWindowTimer = ParryWindowSeconds;
        _parryCooldownTimer = ParryCooldownSeconds;
        ModEntry.DebugLog($"Katana right-click parry window opened: window={ParryWindowSeconds:0.00}s, cooldown={ParryCooldownSeconds:0.00}s.");
    }

    // 左键+右键瞬发已经输入后，等 Katana 从左键普攻动作中恢复，再触发原版冲刺斩。
    private void UpdatePendingRightDash(Katana katana, double dt)
    {
        _rightDashPendingTimer -= dt;
        if (_rightDashPendingTimer <= 0)
        {
            _rightDashPending = false;
            ModEntry.DebugLog("Katana right-click dash queue expired.");
            return;
        }

        if (!katana.isReady())
        {
            return;
        }

        try
        {
            TryTuneKatanaItem(katana.item, "right click");

            _allowRightMouseAsWeaponButton = true;
            var used = TriggerDashSlash(katana);
            ModEntry.DebugLog(
                $"Queued left-then-right Katana dash requested: used={used}, cycle={katana.get_cycle()}, charging={katana.isCharging()}, ready={katana.isReady()}.");
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Right-click Katana dash failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _allowRightMouseAsWeaponButton = false;
            _rightDashPending = false;
            _rightDashPendingTimer = 0;
        }
    }

    // 伤害结算前判断是否弹反成功。成功时返回 false，告诉游戏这次攻击不能命中玩家。
    private static bool HookHeroCanReceiveAttack(Hook_Hero.orig_canReceiveAttack orig, Hero self, AttackData attack)
    {
        if (TryBlockSuppressedShieldAttack(self, attack, "canReceiveAttack.suppressedShield"))
        {
            return false;
        }

        if (TryConsumeParry(self, attack, "canReceiveAttack"))
        {
            return false;
        }

        return orig(self, attack);
    }

    // 伤害入口兜底。某些攻击如果没有经过 canReceiveAttack，就在这里把伤害吃掉。
    private static void HookHeroOnDamage(Hook_Hero.orig_onDamage orig, Hero self, AttackData attack)
    {
        if (TryBlockSuppressedShieldAttack(self, attack, "onDamage.suppressedShield"))
        {
            return;
        }

        if (TryConsumeParry(self, attack, "onDamage"))
        {
            return;
        }

        orig(self, attack);
    }

    // 状态效果入口。弹反成功后的短窗口内，拒绝把毒状态补到主角身上。
    private static void HookHeroSetAffectS(
        Hook_Hero.orig_setAffectS orig,
        Hero self,
        int x,
        double sec,
        Ref<double> val,
        bool? ignoreResist)
    {
        if (_parriedAffectSuppressTimer > 0)
        {
            TryClearParriedDots(self, "Hero.setAffectS.suppressedAffect");
            ModEntry.DebugLog($"Katana parry blocked delayed affect: affect={x}, sec={sec:0.00}.");
            return;
        }

        orig(self, x, sec, val, ignoreResist);
    }

    // 被武士刀弹反消费过的 AttackData，后续都报告为 Block。
    private static bool HookAttackDataIsBlocked(Hook_AttackData.orig_isBlocked orig, AttackData self)
    {
        var key = RuntimeHelpers.GetHashCode(self);
        if (ParriedAttackKeys.Contains(key))
        {
            return true;
        }

        return orig(self);
    }

    // 英雄目标层的攻击预处理。远程、魔法、投掷物通常比 Hero.onDamage 更早经过这里。
    private static void HookHeroAttackTargetPreAttack(Hook_HeroAttackTarget.orig_preAttack orig, HeroAttackTarget self, AttackData attack)
    {
        if (self.parent is Hero hero)
        {
            TryConsumeParry(hero, attack, "HeroAttackTarget.preAttack");
        }

        orig(self, attack);
    }

    // 英雄目标层命中结果兜底：已经弹反的攻击强制显示为 Block。
    private static dc.HitResult HookHeroAttackTargetUpdateHitResult(
        Hook_HeroAttackTarget.orig_updateHitResult orig,
        HeroAttackTarget self,
        dc.HitResult hitResult,
        AttackData attack)
    {
        if (IsParriedAttack(attack))
        {
            return new dc.HitResult.Block();
        }

        return orig(self, hitResult, attack);
    }

    // 底层目标命中结果兜底：只对英雄目标生效。
    private static dc.HitResult HookAttackTargetUpdateHitResult(
        Hook_AttackTargetImpl.orig_updateHitResult orig,
        AttackTargetImpl self,
        dc.HitResult hitResult,
        AttackData attack)
    {
        if (self.parent is Hero && IsParriedAttack(attack))
        {
            return new dc.HitResult.Block();
        }

        return orig(self, hitResult, attack);
    }

    // 底层命中应用兜底：已经弹反的攻击不再应用到英雄，避免远程弹幕绕过 Hero.onDamage。
    private static void HookAttackTargetApplyHit(Hook_AttackTargetImpl.orig_applyHit orig, AttackTargetImpl self, AttackData attack)
    {
        if (self.parent is Hero && IsParriedAttack(attack))
        {
            ModEntry.DebugLog($"Katana parry skipped AttackTargetImpl.applyHit for blocked attack: source={ModEntry.SafeToString(attack.source)}.");
            return;
        }

        orig(self, attack);
    }

    // 普通 Bullet 在正式命中前会带 AttackData 经过这里，最适合做“带盾效果”的弹反。
    private static void HookBulletBeforeHit(Hook_Bullet.orig_beforeHit orig, Bullet self, dc.Entity target, AttackData attack)
    {
        if (target is Hero hero && TryConsumeParry(hero, attack, "Bullet.beforeHit"))
        {
            TryDestroyBullet(self);
            return;
        }

        orig(self, target, attack);
    }

    // Bullet 触碰有效目标的兜底。有些子类可能不走 beforeHit，至少在这里吃掉触碰。
    private static void HookBulletOnTouchValidTarget(Hook_Bullet.orig_onTouchValidTarget orig, Bullet self, dc.Entity target)
    {
        if (target is Hero hero && TryConsumeProjectileTouch(hero, self, "Bullet.onTouchValidTarget"))
        {
            return;
        }

        orig(self, target);
    }

    // Grenade 在 canTouch 阶段就可以拦住；返回 false 可避免原版继续触碰/爆炸到玩家。
    private static bool HookGrenadeCanTouch(Hook_Grenade.orig_canTouch orig, Grenade self, dc.Entity target)
    {
        if (target is Hero hero && TryConsumeProjectileTouch(hero, self, "Grenade.canTouch"))
        {
            return false;
        }

        return orig(self, target);
    }

    // Grenade 触碰兜底。
    private static void HookGrenadeOnTouch(Hook_Grenade.orig_onTouch orig, Grenade self, dc.Entity target)
    {
        if (target is Hero hero && TryConsumeProjectileTouch(hero, self, "Grenade.onTouch"))
        {
            return;
        }

        orig(self, target);
    }

    // 特殊魔法弹兜底。
    private static void HookAnathemaProjectileOnTouchValidEntity(
        Hook_AnathemaProjectile.orig_onTouchValidEntity orig,
        AnathemaProjectile self,
        dc.Entity target)
    {
        if (target is Hero hero && TryConsumeProjectileTouch(hero, self, "AnathemaProjectile.onTouchValidEntity"))
        {
            return;
        }

        orig(self, target);
    }

    // 投斧类实体兜底。
    private static void HookThrowingAxeEntityOnTouchValidEntity(
        Hook_ThrowingAxeEntity.orig_onTouchValidEntity orig,
        ThrowingAxeEntity self,
        dc.Entity target)
    {
        if (target is Hero hero && TryConsumeProjectileTouch(hero, self, "ThrowingAxeEntity.onTouchValidEntity"))
        {
            return;
        }

        orig(self, target);
    }

    // Mob 身体触碰英雄的底层入口。盾兵冲撞这类技能常在这里附近结算。
    private static void HookMobOnTouch(Hook_Mob.orig_onTouch orig, Mob self, dc.Entity target)
    {
        if (target is Hero heroForSuppressed && TryBlockSuppressedShieldContact(heroForSuppressed, self, "Mob.onTouch.suppressedShield"))
        {
            return;
        }

        if (target is Hero hero && TryConsumeMobContactParry(hero, self, "Mob.onTouch"))
        {
            return;
        }

        orig(self, target);
    }

    // Mob 接触攻击入口。比 Hero.canReceiveAttack 更早，专门兜住身体碰撞/冲撞伤害。
    private static void HookMobContactAttack(Hook_Mob.orig_contactAttack orig, Mob self, dc.Entity target)
    {
        if (target is Hero heroForSuppressed && TryBlockSuppressedShieldContact(heroForSuppressed, self, "Mob.contactAttack.suppressedShield"))
        {
            return;
        }

        if (target is Hero hero && TryConsumeMobContactParry(hero, self, "Mob.contactAttack"))
        {
            return;
        }

        orig(self, target);
    }

    // 盾兵专用接触攻击入口。成功弹反时跳过原版，避免冲撞继续结算。
    private static void HookShieldContactAttack(dc.en.mob.Hook_Shield.orig_contactAttack orig, ShieldMob self, dc.Entity target)
    {
        if (target is Hero heroForSuppressed && TryBlockSuppressedShieldContact(heroForSuppressed, self, "Shield.contactAttack.suppressedShield"))
        {
            return;
        }

        if (target is Hero hero && TryConsumeMobContactParry(hero, self, "Shield.contactAttack"))
        {
            return;
        }

        orig(self, target);
    }

    // 盾兵 AI 层兜底。冲撞有可能在 AI 更新里完成方向/速度/伤害准备，不经过 contactAttack。
    private static void HookShieldBehaviourAi(dc.en.mob.Hook_Shield.orig_behaviourAi orig, ShieldMob self)
    {
        if (TrySkipSuppressedShieldStep(self, "Shield.behaviourAi.suppressedShield"))
        {
            return;
        }

        if (TryConsumeShieldStepParry(self, "Shield.behaviourAi"))
        {
            return;
        }

        orig(self);
    }

    // 盾兵 fixedUpdate 层兜底。很多移动碰撞会在这里发生，命中前拦住可以避免后续伤害继续结算。
    private static void HookShieldFixedUpdate(dc.en.mob.Hook_Shield.orig_fixedUpdate orig, ShieldMob self)
    {
        if (TrySkipSuppressedShieldStep(self, "Shield.fixedUpdate.suppressedShield"))
        {
            return;
        }

        if (TryConsumeShieldStepParry(self, "Shield.fixedUpdate"))
        {
            return;
        }

        orig(self);
    }

    // 盾兵 onStep 层兜底。冲撞跨格/贴身那一刻如果走步进逻辑，这里直接吃掉。
    private static void HookShieldOnStep(dc.en.mob.Hook_Shield.orig_onStep orig, ShieldMob self)
    {
        if (TrySkipSuppressedShieldStep(self, "Shield.onStep.suppressedShield"))
        {
            return;
        }

        if (TryConsumeShieldStepParry(self, "Shield.onStep"))
        {
            return;
        }

        orig(self);
    }

    // 盾兵冲撞时的控制/排斥入口。某些冲撞效果可能不走 contactAttack，而走 ccRepel。
    private static void HookShieldCcRepel(dc.en.mob.Hook_Shield.orig_ccRepel orig, ShieldMob self, dc.Entity target)
    {
        if (target is Hero heroForSuppressed && TryBlockSuppressedShieldContact(heroForSuppressed, self, "Shield.ccRepel.suppressedShield"))
        {
            return;
        }

        if (target is Hero hero && TryConsumeMobContactParry(hero, self, "Shield.ccRepel"))
        {
            return;
        }

        orig(self, target);
    }

    // 背盾怪也有同类覆盖实现，顺手兼容，避免同样问题换个盾兵变种复现。
    private static void HookBackShieldContactAttack(dc.en.mob.Hook_BackShield.orig_contactAttack orig, BackShieldMob self, dc.Entity target)
    {
        if (target is Hero heroForSuppressed && TryBlockSuppressedShieldContact(heroForSuppressed, self, "BackShield.contactAttack.suppressedShield"))
        {
            return;
        }

        if (target is Hero hero && TryConsumeMobContactParry(hero, self, "BackShield.contactAttack"))
        {
            return;
        }

        orig(self, target);
    }

    // 背盾怪的冲撞/排斥入口。
    private static void HookBackShieldCcRepel(dc.en.mob.Hook_BackShield.orig_ccRepel orig, BackShieldMob self, dc.Entity target)
    {
        if (target is Hero heroForSuppressed && TryBlockSuppressedShieldContact(heroForSuppressed, self, "BackShield.ccRepel.suppressedShield"))
        {
            return;
        }

        if (target is Hero hero && TryConsumeMobContactParry(hero, self, "BackShield.ccRepel"))
        {
            return;
        }

        orig(self, target);
    }

    // 背盾怪 AI 层兜底。虽然当前问题是普通盾兵，但同类盾系冲撞一起覆盖。
    private static void HookBackShieldBehaviourAi(dc.en.mob.Hook_BackShield.orig_behaviourAi orig, BackShieldMob self)
    {
        if (TrySkipSuppressedShieldStep(self, "BackShield.behaviourAi.suppressedShield"))
        {
            return;
        }

        if (TryConsumeShieldStepParry(self, "BackShield.behaviourAi"))
        {
            return;
        }

        orig(self);
    }

    // 如果弹反窗口有效，则消费窗口并抵消攻击。
    private static bool TryConsumeParry(Hero hero, AttackData? attack, string reason)
    {
        if (!ModEntry.IsRightClickParryEnabled()) return false;
        if (_parryWindowTimer <= 0) return false;
        if (attack == null) return false;
        if (FindMainKatana(hero) == null) return false;

        _parryWindowTimer = 0;

        var source = attack.source;
        MarkAttackAsShieldBlock(attack);
        var destroyedProjectile = TryDestroyParriedProjectile(source);
        var sweptProjectiles = SweepNearbyParriedProjectiles(hero);
        var playedAnim = TryPlayKatanaSecondStrikeAnimation(hero);
        SuppressParriedAffects(hero, reason);
        KeepProjectileParryWindowOpenIfNeeded(source, sweptProjectiles, reason);

        try
        {
            hero.onHitGlobalShield(attack);
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry global shield feedback failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            hero.onPerfectParry(attack);
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry feedback failed: {ex.GetType().Name}: {ex.Message}");
        }

        ModEntry.DebugLog(
            $"Katana parry consumed incoming attack: reason={reason}, source={ModEntry.SafeToString(source)}, destroyedProjectile={destroyedProjectile}, sweptProjectiles={sweptProjectiles}, secondStrikeAnim={playedAnim}.");
        return true;
    }

    // 没有 AttackData 的 Mob 接触/冲撞弹反兜底。
    // 成功时跳过原版 Mob.onTouch/contactAttack，避免冲撞继续造成伤害或击退。
    private static bool TryConsumeMobContactParry(Hero hero, Mob mob, string reason)
    {
        if (!ModEntry.IsRightClickParryEnabled()) return false;
        if (_parryWindowTimer <= 0) return false;
        if (FindMainKatana(hero) == null) return false;

        _parryWindowTimer = 0;

        var playedAnim = TryPlayKatanaSecondStrikeAnimation(hero);

        ModEntry.DebugLog(
            $"Katana parry consumed mob contact: reason={reason}, mob={ModEntry.SafeToString(mob.type)}, secondStrikeAnim={playedAnim}.");
        return true;
    }

    // 盾兵冲撞没有 target 参数时的专用兜底。
    // 只在“右键弹反窗口仍然打开 + 主角装备 Katana + 盾兵已经贴身”三个条件都满足时消费窗口。
    private static bool TryConsumeShieldStepParry(Mob mob, string reason)
    {
        if (!ModEntry.IsRightClickParryEnabled()) return false;
        if (_parryWindowTimer <= 0) return false;

        var hero = _lastHero;
        if (hero == null) return false;
        if (hero.destroyed) return false;
        if (FindMainKatana(hero) == null) return false;
        if (!IsEntityNearHero(hero, mob, ParryShieldStepSweepCx, ParryShieldStepSweepCy)) return false;

        _parryWindowTimer = 0;

        var playedAnim = TryPlayKatanaSecondStrikeAnimation(hero);
        SuppressShieldMob(mob);

        ModEntry.DebugLog(
            $"Katana parry consumed shield step: reason={reason}, mob={ModEntry.SafeToString(mob.type)}, secondStrikeAnim={playedAnim}.");
        return true;
    }

    // 每帧递减盾兵压制时间，时间归零后移除记录。
    private static void UpdateSuppressedShieldMobs(double dt)
    {
        if (SuppressedShieldMobTimers.Count == 0) return;

        foreach (var key in SuppressedShieldMobTimers.Keys.ToArray())
        {
            var next = SuppressedShieldMobTimers[key] - dt;
            if (next <= 0)
            {
                SuppressedShieldMobTimers.Remove(key);
            }
            else
            {
                SuppressedShieldMobTimers[key] = next;
            }
        }
    }

    // 记录一个已经被弹反过的盾兵，让它后续短时间内不能继续补冲撞伤害。
    private static void SuppressShieldMob(Mob mob)
    {
        SuppressedShieldMobTimers[RuntimeHelpers.GetHashCode(mob)] = ShieldParrySuppressSeconds;
    }

    // 判断这个 Mob 是否处于盾兵冲撞弹反后的压制期。
    private static bool IsSuppressedShieldMob(dc.Entity? entity)
    {
        if (entity is not Mob mob) return false;

        return SuppressedShieldMobTimers.ContainsKey(RuntimeHelpers.GetHashCode(mob));
    }

    // 压制期内，如果盾兵再次生成 AttackData，直接按格挡处理并阻止命中。
    private static bool TryBlockSuppressedShieldAttack(Hero hero, AttackData? attack, string reason)
    {
        if (attack == null) return false;
        if (!IsSuppressedShieldMob(attack.source)) return false;

        MarkAttackAsShieldBlock(attack);

        ModEntry.DebugLog(
            $"Katana parry blocked suppressed shield attack: reason={reason}, source={ModEntry.SafeToString(attack.source)}.");
        return true;
    }

    // 压制期内，如果盾兵又触发身体接触/冲撞排斥，直接跳过原版逻辑。
    private static bool TryBlockSuppressedShieldContact(Hero hero, Mob mob, string reason)
    {
        if (!IsSuppressedShieldMob(mob)) return false;

        ModEntry.DebugLog(
            $"Katana parry blocked suppressed shield contact: reason={reason}, mob={ModEntry.SafeToString(mob.type)}.");
        return true;
    }

    // 压制期内短暂跳过盾兵自己的步进/AI，让冲撞不会在下一帧继续推进。
    private static bool TrySkipSuppressedShieldStep(Mob mob, string reason)
    {
        if (!IsSuppressedShieldMob(mob)) return false;

        ModEntry.DebugLog(
            $"Katana parry skipped suppressed shield step: reason={reason}, mob={ModEntry.SafeToString(mob.type)}.");
        return true;
    }

    // 没有 AttackData 的弹幕/投掷物触碰兜底。直接消费窗口、播放动作，并处理投掷物本体。
    private static bool TryConsumeProjectileTouch(Hero hero, dc.Entity projectile, string reason)
    {
        if (!ModEntry.IsRightClickParryEnabled()) return false;
        if (_parryWindowTimer <= 0) return false;
        if (FindMainKatana(hero) == null) return false;

        _parryWindowTimer = 0;

        var destroyedProjectile = TryDestroyParriedProjectile(projectile);
        var sweptProjectiles = SweepNearbyParriedProjectiles(hero);
        var playedAnim = TryPlayKatanaSecondStrikeAnimation(hero);
        SuppressParriedAffects(hero, reason);
        KeepProjectileParryWindowOpenIfNeeded(projectile, sweptProjectiles, reason);

        ModEntry.DebugLog(
            $"Katana parry consumed projectile touch: reason={reason}, projectile={ModEntry.SafeToString(projectile)}, destroyedProjectile={destroyedProjectile}, sweptProjectiles={sweptProjectiles}, secondStrikeAnim={playedAnim}.");
        return true;
    }

    // 弹反成功后开启短暂状态压制，并立刻清一次毒。
    // 这主要处理毒飞镖/毒箭：直伤已被弹反，但毒状态可能在后续状态入口补挂。
    private static void SuppressParriedAffects(Hero hero, string reason)
    {
        _parriedAffectSuppressTimer = ParriedAffectSuppressSeconds;
        TryClearParriedDots(hero, reason);
    }

    // 飞行道具弹反后保留短暂窗口，允许同一波高速飞镖连续被弹。
    private static void KeepProjectileParryWindowOpenIfNeeded(dc.Entity? source, int sweptProjectiles, string reason)
    {
        if (!IsProjectileParrySource(source) && sweptProjectiles <= 0 && !IsProjectileParryReason(source, reason))
        {
            return;
        }

        _parryWindowTimer = DotNetMath.Max(_parryWindowTimer, ProjectileChainParryWindowSeconds);
        ModEntry.DebugLog(
            $"Katana parry kept projectile chain window: reason={reason}, window={_parryWindowTimer:0.00}s, sweptProjectiles={sweptProjectiles}.");
    }

    // 判断弹反来源是否是飞行道具/投掷物。
    private static bool IsProjectileParrySource(dc.Entity? source)
    {
        return source is Bullet
            or Grenade
            or AnathemaProjectile
            or ThrowingAxeEntity;
    }

    // 有些飞镖的 AttackData.source 是 null，只能靠 hook reason 判断它来自飞行道具链路。
    private static bool IsProjectileParryReason(dc.Entity? source, string reason)
    {
        return reason.Contains("Bullet", StringComparison.Ordinal)
            || reason.Contains("Projectile", StringComparison.Ordinal)
            || reason.Contains("Grenade", StringComparison.Ordinal)
            || reason.Contains("ThrowingAxe", StringComparison.Ordinal)
            || (source == null && reason == "canReceiveAttack");
    }

    // 清掉弹反飞行道具后可能残留的 DOT。
    // removeAllAffects(Poison) 处理已知毒 id，cleanDOT 兜住游戏把毒飞镖归到 DOT 层的情况。
    private static void TryClearParriedDots(Hero hero, string reason)
    {
        try
        {
            var poison = (int)dc.DamageType.Indexes.Poison;
            var hadPoison = hero.hasAffect(poison);
            hero.removeAllAffects(poison);
            hero.cleanDOT();

            ModEntry.DebugLog($"Katana parry cleared parried DOTs: reason={reason}, hadPoison={hadPoison}.");
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry clear DOT failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 盾兵冲撞等“身体碰撞式”攻击，有时不会带着 AttackData 进入 Hero.canReceiveAttack。
    // 因此在弹反窗口还开着时，主动检查玩家贴身范围内的冲撞敌人并抵消本次接触。
    private static bool TryConsumeNearbyChargeParry(Hero hero)
    {
        if (!ModEntry.IsRightClickParryEnabled()) return false;
        if (_parryWindowTimer <= 0) return false;
        if (FindMainKatana(hero) == null) return false;

        var mob = FindNearbyParryChargeMob(hero);
        if (mob == null) return false;

        _parryWindowTimer = 0;

        var playedAnim = TryPlayKatanaSecondStrikeAnimation(hero);

        ModEntry.DebugLog(
            $"Katana parry consumed nearby charge: mob={ModEntry.SafeToString(mob.type)}, secondStrikeAnim={playedAnim}.");
        return true;
    }

    // 找贴近玩家的冲撞/身体碰撞类敌人。
    // 这里不再只限制 Shield：有些敌人的代理名或 type 不一定稳定带 Shield，
    // 而冲撞伤害又可能发生在身体接触前后几帧，所以放宽成“贴身任意 Mob”。
    private static Mob? FindNearbyParryChargeMob(Hero hero)
    {
        var entities = hero._level?.entities;
        if (entities == null) return null;

        try
        {
            for (var i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Mob mob) continue;
                if (mob.destroyed) continue;
                if (!IsEntityNearHero(hero, mob, ParryChargeSweepCx, ParryChargeSweepCy)) continue;

                return mob;
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry nearby charge scan failed: {ex.GetType().Name}: {ex.Message}");
        }

        return null;
    }

    // 判断某次攻击是否已经被武士刀弹反消费。
    private static bool IsParriedAttack(AttackData? attack)
    {
        if (attack == null) return false;

        try
        {
            return ParriedAttackKeys.Contains(RuntimeHelpers.GetHashCode(attack));
        }
        catch
        {
            return false;
        }
    }

    // 把本次攻击处理成盾牌格挡：记录 Block、设置 hitResult、并把基础伤害压到 0。
    private static void MarkAttackAsShieldBlock(AttackData attack)
    {
        try
        {
            ParriedAttackKeys.Add(RuntimeHelpers.GetHashCode(attack));
        }
        catch
        {
            // Hash 记录失败不会影响伤害抵消。
        }

        try
        {
            attack.hitResult = new dc.HitResult.Block();
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry set hitResult block failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            attack.overrideBaseDamage(0);
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry overrideBaseDamage failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 弹反成功时，只借用 Katana 左键普攻第二段的动画准备逻辑，不主动调用 Execute，避免额外打出一段伤害。
    private static bool TryPlayKatanaSecondStrikeAnimation(Hero hero)
    {
        var katana = FindMainKatana(hero);
        if (katana == null) return false;

        try
        {
            // cycle=1 对应 strikeChain 的第二段普攻；prepare 会使用当前 cycle 的攻击动画。
            var previousCycle = katana.get_cycle();
            katana.set_cycle(1);
            katana.prepare(1.0);
            katana.set_cycle(previousCycle);

            ModEntry.DebugLog($"Katana parry played second normal strike animation: previousCycle={previousCycle}.");
            return true;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry second strike animation failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // 投掷物/魔法弹弹反成功时直接移除实体，避免它继续飞行或发生二次触碰。
    private static bool TryDestroyParriedProjectile(dc.Entity? source)
    {
        switch (source)
        {
            case Grenade grenade:
                return TryDestroyEntity(grenade, "grenade");
            case Bullet bullet:
                return TryDestroyBullet(bullet);
            case AnathemaProjectile anathemaProjectile:
                return TryDestroyEntity(anathemaProjectile, "anathema projectile");
            case ThrowingAxeEntity throwingAxeEntity:
                return TryDestroyEntity(throwingAxeEntity, "throwing axe projectile");
            default:
                return false;
        }
    }

    // 处理普通子弹/魔法弹。Bullet 自带 kill()，优先调用它，让原版子弹清理逻辑自己收尾。
    private static bool TryDestroyBullet(Bullet bullet)
    {
        try
        {
            if (bullet.destroyed) return false;

            bullet.kill();
            return true;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry bullet kill failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // 处理 Bullet 以外的投掷物。它们大多继承 Entity，destroy() 会执行原版实体销毁流程。
    private static bool TryDestroyEntity(dc.Entity projectile, string label)
    {
        try
        {
            if (projectile.destroyed) return false;

            projectile.destroy();
            return true;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry {label} destroy failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // 弹反成功后额外扫描玩家附近的投掷物实体。
    // 这是给“伤害走 Hero.canReceiveAttack，但投掷物实体没有走 Bullet/Grenade touch hook”的情况兜底。
    private static int SweepNearbyParriedProjectiles(Hero hero)
    {
        var entities = hero._level?.entities;
        if (entities == null) return 0;

        var destroyed = 0;

        try
        {
            for (var i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not dc.Entity entity) continue;
                if (!IsParryDestroyableProjectile(entity)) continue;
                if (!IsEntityNearHero(hero, entity, ParryProjectileSweepCx, ParryProjectileSweepCy)) continue;

                if (TryDestroyParriedProjectile(entity))
                {
                    destroyed++;
                    TryUnregisterDestroyedProjectile(hero, entity);
                }
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry projectile sweep failed: {ex.GetType().Name}: {ex.Message}");
        }

        return destroyed;
    }

    // 只允许清理确定是投掷物/弹幕的实体，避免误删附近敌人、掉落物或交互物。
    private static bool IsParryDestroyableProjectile(dc.Entity entity)
    {
        return entity is Bullet
            or Grenade
            or AnathemaProjectile
            or ThrowingAxeEntity;
    }

    // 用格子坐标判断实体是否贴近玩家；弹反时飞镖基本就在这个小范围内。
    private static bool IsEntityNearHero(Hero hero, dc.Entity entity, int maxCxDistance, int maxCyDistance)
    {
        try
        {
            return DotNetMath.Abs(entity.cx - hero.cx) <= maxCxDistance
                && DotNetMath.Abs(entity.cy - hero.cy) <= maxCyDistance;
        }
        catch
        {
            return false;
        }
    }

    // destroy 后顺手从关卡实体集合注销。某些实体仅 destroy 可能还会残留一帧显示或继续更新。
    private static void TryUnregisterDestroyedProjectile(Hero hero, dc.Entity entity)
    {
        var level = entity._level ?? hero._level;

        try
        {
            level?.unregisterEntity(entity);
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry projectile unregister failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            RemoveFromArray(level?.entities, entity);
            RemoveFromArray(level?.qTreeEntities, entity);
            RemoveFromArray(level?.savedEntities, entity);
            RemoveFromArray(level?.entitiesGC, entity);
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry projectile array removal failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 从 Haxe 数组里移除实体。while 是为了处理异常重复注册。
    private static void RemoveFromArray(dynamic? array, dc.Entity entity)
    {
        if (array == null) return;

        try
        {
            while (array.removeDyn(entity))
            {
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana parry RemoveFromArray failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 左键普攻后，在短时间内允许鼠标右键单击触发 Katana 冲刺斩。
    private void UpdateRightMouseDash(Hero hero, double dt)
    {
        var leftMouseDown = IsLeftMouseDown();
        var leftPressedThisFrame = leftMouseDown && !_lastLeftMouseDown;
        _lastLeftMouseDown = leftMouseDown;

        var rightMouseDown = IsRightMouseDown();
        var pressedThisFrame = rightMouseDown && !_lastRightMouseDown;
        _lastRightMouseDown = rightMouseDown;

        var katana = FindMainKatana(hero);
        if (katana == null)
        {
            _rightDashArmed = false;
            _rightDashComboTimer = 0;
            return;
        }

        if (leftPressedThisFrame)
        {
            _rightDashArmed = true;
            _rightDashComboTimer = RightDashComboWindowSeconds;
            ModEntry.DebugLog("Katana right-click dash armed by left click.");
        }

        if (_rightDashArmed)
        {
            _rightDashComboTimer -= dt;
            if (_rightDashComboTimer <= 0)
            {
                _rightDashArmed = false;
                ModEntry.DebugLog("Katana right-click dash arm expired.");
            }
        }

        if (pressedThisFrame && _rightDashArmed)
        {
            _rightDashPending = true;
            _rightDashPendingTimer = RightDashPendingWindowSeconds;
            _rightDashArmed = false;
            _rightDashComboTimer = 0;
            ModEntry.DebugLog("Katana right-click dash queued after left click.");
        }

        if (!_rightDashPending) return;

        _rightDashPendingTimer -= dt;
        if (_rightDashPendingTimer <= 0)
        {
            _rightDashPending = false;
            ModEntry.DebugLog("Katana right-click dash queue expired.");
            return;
        }

        if (!katana.isReady())
        {
            return;
        }

        try
        {
            TryTuneKatanaItem(katana.item, "right click");

            _allowRightMouseAsWeaponButton = true;
            var used = TriggerDashSlash(katana);
            ModEntry.DebugLog(
                $"Queued left-then-right Katana dash requested: used={used}, cycle={katana.get_cycle()}, charging={katana.isCharging()}, ready={katana.isReady()}.");
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Right-click Katana dash failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _allowRightMouseAsWeaponButton = false;
            _rightDashPending = false;
            _rightDashPendingTimer = 0;
        }
    }

    // 关闭选项或失去 Katana 时，清空输入连招状态。
    private void ResetRightDashComboState()
    {
        _lastLeftMouseDown = false;
        _lastRightMouseDown = false;
        _rightDashComboTimer = 0;
        _rightDashArmed = false;
        _rightDashPending = false;
        _rightDashPendingTimer = 0;
        _allowRightMouseAsWeaponButton = false;
        _parryWindowTimer = 0;
        _parryCooldownTimer = 0;
    }

    // 触发原版完整蓄力冲刺斩。
    // 注意：这里不能直接 _executeImpl 或把第 4 段当普通攻击打出去，否则会绕过 Katana
    // 自己的 dynamicChargeExecute / tryTeleport / dash hit 逻辑，表现就不是原版完整技能。
    private static bool TriggerDashSlash(Katana katana)
    {
        ResetKatanaDashState(katana);
        CancelCurrentKatanaAction(katana);
        PrepareKatanaDashState(katana);

        try
        {
            var used = katana.tryToUse();
            ModEntry.DebugLog($"Katana tryToUse dash attempt: used={used}, cycle={katana.get_cycle()}, charging={katana.isCharging()}, ready={katana.isReady()}.");
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana tryToUse dash attempt failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            PrepareKatanaDashState(katana);
            var used = katana.onExecute();
            ModEntry.DebugLog($"Katana onExecute dash attempt: used={used}, cycle={katana.get_cycle()}, charging={katana.isCharging()}, ready={katana.isReady()}.");
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana onExecute dash attempt failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            PrepareKatanaDashState(katana);
            katana.dynamicChargeExecute();
            ModEntry.DebugLog($"Katana dynamicChargeExecute dash attempt completed: cycle={katana.get_cycle()}, charging={katana.isCharging()}, ready={katana.isReady()}.");
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana dynamic charge execute failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            PrepareKatanaDashState(katana);
            katana._executeImpl(1.0);
            ModEntry.DebugLog($"Katana _executeImpl dash fallback completed: cycle={katana.get_cycle()}, charging={katana.isCharging()}, ready={katana.isReady()}.");
            return true;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana _executeImpl dash fallback failed: {ex.GetType().Name}: {ex.Message}");
        }

        // 如果专属入口在某些状态下拒绝，再回退到原版 tryToUse，但不再直接 _executeImpl。
        try
        {
            ResetKatanaDashState(katana);
            CancelCurrentKatanaAction(katana);
            PrepareKatanaDashState(katana);
            return katana.tryToUse();
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana tryToUse fallback failed: {ex.GetType().Name}: {ex.Message}");
        }

        return false;
    }

    // 伪造原版“第 4 段已经蓄满，准备释放冲刺斩”的状态。
    private static void PrepareKatanaDashState(Katana katana)
    {
        katana.set_cycle(3);
        katana.nextIsChargeAtk = true;
        katana.katanaChargeF = 9999;
        katana.atkTpDmgMul = 1.0;
    }

    // 左键普攻后接右键派生时，先清掉上一段攻击留下的动画/控制状态。
    private static void CancelCurrentKatanaAction(Katana katana)
    {
        try
        {
            katana.tryToCancel(true);
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana tryToCancel before dash failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            katana.interrupt();
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Katana interrupt before dash failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 清理 Katana/Weapon 上会阻止下一次释放的状态。
    private static void ResetKatanaDashState(Katana katana)
    {
        try
        {
            katana.cancelDashCharge();
        }
        catch
        {
            // 某些状态下没有正在蓄力，跳过即可。
        }

        try
        {
            katana.requireRelease = false;
            katana.needButtonRelease = false;
            katana.anticipateNext = false;
            katana.nextIsChargeAtk = false;
            katana.katanaChargeF = 0;
            katana.currentStart = 0;
            katana.currentEnd = 0;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Reset Katana dash state failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 在开局窗口内给玩家脚边生成一把金色品质、满随机词条的 Katana。
    private void TryDropStartupPerfectKatana(Hero hero, double dt)
    {
        if (_startupPerfectKatanaDropped) return;
        if (!ModEntry.IsStartupPerfectKatanaEnabled()) return;

        _startupPerfectKatanaWindowLeft -= dt;
        if (_startupPerfectKatanaWindowLeft <= 0) return;

        var level = hero._level;
        if (level?.map == null) return;

        var mapId = ModEntry.SafeToString(level.map.id);
        if (!LooksLikeStartMap(mapId))
        {
            return;
        }

        _startupPerfectKatanaDropped = true;

        if (HasEquippedLegendaryKatana(hero))
        {
            ModEntry.DebugLog($"Startup perfect Katana skipped: hero already has equipped legendary Katana, map={mapId}.");
            return;
        }

        var item = CreateStartupPerfectKatana();
        if (item == null)
        {
            ModEntry.DebugLog("Startup perfect Katana skipped: item creation failed.");
            return;
        }

        if (DropItemAtHero(hero, item))
        {
            ModEntry.DebugLog($"Startup perfect Katana dropped: map={mapId}, hero=({hero.cx},{hero.cy}), level={StartupPerfectKatanaItemLevel}.");
        }
        else
        {
            ModEntry.DebugLog($"Startup perfect Katana drop failed after item creation: map={mapId}, hero=({hero.cx},{hero.cy}).");
        }
    }

    // 判断玩家当前主武器槽是否已经装备金色 Katana。
    private static bool HasEquippedLegendaryKatana(Hero hero)
    {
        try
        {
            var mainWeapons = hero.weaponsManager?.mainWeapons;
            if (mainWeapons == null) return false;

            for (var i = 0; i < mainWeapons.length; i++)
            {
                if (mainWeapons.getDyn(i) is not Weapon weapon) continue;
                if (!IsKatanaItem(weapon.item)) continue;
                if (HasAffix(weapon.item, LegendaryAffix)) return true;
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Check equipped legendary Katana failed: {ex.GetType().Name}: {ex.Message}");
        }

        return false;
    }

    // 安全检查物品是否拥有指定词条。
    private static bool HasAffix(InventItem? item, string affixId)
    {
        try
        {
            return item != null && item.hasAffix(affixId.AsHaxeString());
        }
        catch
        {
            return false;
        }
    }

    // 判断当前地图是否像出生点地图。
    private static bool LooksLikeStartMap(string mapId)
    {
        if (string.IsNullOrWhiteSpace(mapId)) return false;

        return mapId.Contains("Prison", StringComparison.OrdinalIgnoreCase)
            || mapId.Contains("Start", StringComparison.OrdinalIgnoreCase)
            || mapId.Contains("PQ", StringComparison.OrdinalIgnoreCase);
    }

    // 创建开局测试用 Katana：高物品等级、金色品质、随机满词条。
    private static InventItem? CreateStartupPerfectKatana()
    {
        try
        {
            var item = new InventItem(new InventItemKind.Weapon(KatanaItemId.AsHaxeString()));
            item.setItemLevel(StartupPerfectKatanaItemLevel);

            var legendaryAdded = TryAddAffix(item, LegendaryAffix);
            var randomAffixesAdded = AddRandomStartupAffixes(item, StartupPerfectKatanaRandomAffixCount);

            TryTuneKatanaItem(item, "startup perfect katana");

            ModEntry.DebugLog(
                $"Startup perfect Katana created: legendaryAdded={legendaryAdded}, randomAffixesAdded={randomAffixesAdded}, itemLevel={StartupPerfectKatanaItemLevel}.");
            return item;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Create startup perfect Katana failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // 从词条池随机抽取若干个词条写到测试 Katana 上。
    private static int AddRandomStartupAffixes(InventItem item, int count)
    {
        var candidates = StartupKatanaAffixPool.ToArray();
        Shuffle(candidates);

        var added = 0;
        foreach (var affix in candidates)
        {
            if (added >= count) break;
            if (TryAddAffix(item, affix)) added++;
        }

        return added;
    }

    // Fisher-Yates 洗牌，避免每次开局词条顺序固定。
    private static void Shuffle<T>(T[] values)
    {
        for (var i = values.Length - 1; i > 0; i--)
        {
            var j = Random.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    // 强制添加词条。ignoreChecks=true 让测试武器可以突破普通随机池限制。
    private static bool TryAddAffix(InventItem item, string affixId)
    {
        try
        {
            if (item.hasAffix(affixId.AsHaxeString())) return false;

            var ignoreChecks = true;
            item.addAffix(affixId.AsHaxeString(), new Ref<bool>(ref ignoreChecks));
            return true;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Add startup Katana affix failed: affix={affixId}, {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // 把创建好的武器实体掉在玩家位置。失败时不直接塞进背包，保持“地面可见、可捡”的测试语义。
    private static bool DropItemAtHero(Hero hero, InventItem item)
    {
        try
        {
            var inArmory = false;
            var drop = new ItemDrop(hero._level, hero.cx, hero.cy, item, true, new Ref<bool>(ref inArmory));
            drop.init();
            drop.onDropAsLoot();
            drop.dx = hero.dx;
            drop.dy = hero.dy;
            return true;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Drop startup perfect Katana failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // 扫描玩家主武器和背包里的 Katana，保证捡起后不切武器也能应用攻击参数。
    private void TuneKatanaItemsOwnedByHero(Hero hero)
    {
        try
        {
            var inventoryItems = hero.inventory?.items;
            if (inventoryItems != null)
            {
                for (var i = 0; i < inventoryItems.length; i++)
                {
                    if (inventoryItems.getDyn(i) is InventItem item)
                    {
                        TryTuneKatanaItemOnce(item, "inventory scan");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Inventory Katana scan failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var mainWeapons = hero.weaponsManager?.mainWeapons;
            if (mainWeapons != null)
            {
                for (var i = 0; i < mainWeapons.length; i++)
                {
                    if (mainWeapons.getDyn(i) is Weapon weapon)
                    {
                        TryTuneKatanaItemOnce(weapon.item, "main weapon scan");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Main weapon Katana scan failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 玩家聚焦地面 Katana 时也应用攻击参数，保证拾取前后表现一致。
    private void TuneFocusedKatanaDrop(Hero hero)
    {
        try
        {
            if (hero.focused is ItemDrop drop)
            {
                TryTuneKatanaItemOnce(drop.item, "focused drop");
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Focused Katana drop tune failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 处理某个 InventItem。内部会保证攻击链不重复缩放。
    private void TryTuneKatanaItemOnce(InventItem? item, string reason)
    {
        if (!IsKatanaItem(item)) return;

        TryTuneKatanaItem(item!, reason);
    }

    // 修改 Katana 攻击参数。
    private static void TryTuneKatanaItem(InventItem? item, string reason)
    {
        if (!IsKatanaItem(item)) return;

        var strikeFieldsChanged = TuneStrikeChain(item!);

        if (strikeFieldsChanged > 0 || reason == "right click")
        {
            ModEntry.DebugLog(
                $"Katana tuned: reason={reason}, strikeFieldsChanged={strikeFieldsChanged}.");
            return;
        }

        var key = RuntimeHelpers.GetHashCode(item!);
        if (LoggedUnchangedItemKeys.Add(key))
        {
            ModEntry.DebugLog(
                $"Katana already tuned: reason={reason}, strikeFieldsChanged=0.");
        }
    }

    // 判断 InventItem 是否是原版 Katana。
    private static bool IsKatanaItem(InventItem? item)
    {
        try
        {
            return string.Equals(ModEntry.SafeToString(item?._itemData?.id), KatanaItemId, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    // 修改 Katana 的 strikeChain。前三段是普攻，第四段按右键瞬发开关切换参数。
    private static int TuneStrikeChain(InventItem item)
    {
        try
        {
            var strikeChain = item.getWeaponData()?.strikeChain;
            if (strikeChain == null) return 0;

            var changed = 0;
            for (var i = 0; i < strikeChain.length; i++)
            {
                if (strikeChain.getDyn(i) is not IHashlinkFieldObject strike) continue;

                if (i < 3)
                {
                    changed += TuneNormalStrikeOnce(strike, i);
                }
                else if (i == 3)
                {
                    changed += TuneDashStrikeByConfig(strike);
                }
            }

            return changed;
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Tune Katana strike chain failed: {ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    // 基础普攻增强只执行一次，避免共享 CDB 数据被重复缩放。
    private static int TuneNormalStrikeOnce(IHashlinkFieldObject strike, int strikeIndex)
    {
        if (_katanaNormalStrikesTuned) return 0;

        var changed = TuneNormalStrike(strike);

        // 第三段普攻处理完后标记完成。下一次扫描同一份共享 CDB 数据时不再重复缩放。
        if (strikeIndex >= 2)
        {
            _katanaNormalStrikesTuned = true;
        }

        return changed;
    }

    // 加快前三段普攻。
    private static int TuneNormalStrike(IHashlinkFieldObject strike)
    {
        var changed = 0;
        if (ScaleNumberField(strike, "coolDown", NormalStrikeTimeMultiplier)) changed++;
        if (ScaleNumberField(strike, "charge", NormalStrikeTimeMultiplier)) changed++;
        if (ScaleNumberField(strike, "lockCtrlAfter", NormalStrikeTimeMultiplier)) changed++;
        if (ScaleNumberField(strike, "hitFrame", NormalStrikeTimeMultiplier)) changed++;
        if (ScaleNumberField(strike, "animSpd", NormalStrikeAnimMultiplier)) changed++;
        return changed;
    }

    // 根据设置切换第四段冲刺斩参数。
    private static int TuneDashStrikeByConfig(IHashlinkFieldObject strike)
    {
        var instantEnabled = ModEntry.IsRightClickInstantDashEnabled();
        var mode = instantEnabled ? "instant" : "original";
        if (_dashStrikeAppliedMode == mode) return 0;

        var changed = instantEnabled ? TuneDashStrikeInstant(strike) : RestoreDashStrikeOriginal(strike);
        _dashStrikeAppliedMode = mode;

        return changed;
    }

    // 把第四段冲刺斩改成右键瞬发、加长距离。
    private static int TuneDashStrikeInstant(IHashlinkFieldObject strike)
    {
        return SetDashStrikeInstantValues(strike, DashRange, DashAreaWidth, DashDuration, 3, 1.75);
    }

    // 写入瞬发冲刺斩字段。
    private static int SetDashStrikeInstantValues(
        IHashlinkFieldObject strike,
        double range,
        double areaWidth,
        double duration,
        int count,
        double animSpeed)
    {
        var changed = 0;

        // 保留 dynamicCharge=3，让 Katana 仍走原版蓄力冲刺斩专属逻辑；只把蓄力时间压到 0。
        if (SetField(strike, "charge", 0.0)) changed++;
        if (SetField(strike, "dynamicCharge", 3)) changed++;
        if (SetField(strike, "coolDown", 0.12)) changed++;
        if (SetField(strike, "lockCtrlAfter", 0.12)) changed++;
        if (SetField(strike, "hitFrame", 1)) changed++;
        if (SetField(strike, "animSpd", animSpeed)) changed++;

        if (TryGetFieldObject(strike, "props", out var props))
        {
            if (SetField(props, "range", range)) changed++;
            if (SetField(props, "fullCharge", 0.0)) changed++;
            if (SetField(props, "duration", duration)) changed++;
            if (SetField(props, "count", count)) changed++;
        }

        if (TryGetFieldObject(strike, "area", out var area))
        {
            if (SetField(area, "width", areaWidth)) changed++;
            if (SetField(area, "offsetCaseX", 1.0)) changed++;
        }

        return changed;
    }

    // 恢复第四段为原版左键长按蓄力参数。
    private static int RestoreDashStrikeOriginal(IHashlinkFieldObject strike)
    {
        var changed = 0;

        if (SetField(strike, "charge", OriginalDashCharge)) changed++;
        if (SetField(strike, "dynamicCharge", OriginalDashDynamicCharge)) changed++;
        if (SetField(strike, "coolDown", 0.4)) changed++;
        if (SetField(strike, "lockCtrlAfter", 0.5)) changed++;
        if (SetField(strike, "hitFrame", 6)) changed++;
        if (SetField(strike, "animSpd", 1.0)) changed++;

        if (TryGetFieldObject(strike, "props", out var props))
        {
            if (SetField(props, "range", OriginalDashRange)) changed++;
            if (SetField(props, "fullCharge", OriginalDashFullCharge)) changed++;
            if (SetField(props, "duration", OriginalDashDuration)) changed++;
            if (SetField(props, "count", 2)) changed++;
        }

        if (TryGetFieldObject(strike, "area", out var area))
        {
            if (SetField(area, "width", OriginalDashAreaWidth)) changed++;
            if (SetField(area, "offsetCaseX", 0.5)) changed++;
        }

        return changed;
    }

    // 按倍率缩放数值字段。
    private static bool ScaleNumberField(IHashlinkFieldObject fields, string name, double multiplier)
    {
        try
        {
            var value = fields.GetFieldValue(name);
            switch (value)
            {
                case double d:
                    fields.SetFieldValue(name, d * multiplier);
                    return true;
                case float f:
                    fields.SetFieldValue(name, f * (float)multiplier);
                    return true;
                case int i:
                    fields.SetFieldValue(name, DotNetMath.Max(0, (int)DotNetMath.Round(i * multiplier)));
                    return true;
            }
        }
        catch
        {
            // 字段不存在时跳过。不同攻击段字段不完全一致。
        }

        return false;
    }

    // 设置字段值。
    private static bool SetField(IHashlinkFieldObject fields, string name, object value)
    {
        try
        {
            fields.SetFieldValue(name, value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 读取动态子对象字段，例如 strike.props / strike.area。
    private static bool TryGetFieldObject(IHashlinkFieldObject fields, string name, out IHashlinkFieldObject value)
    {
        value = null!;

        try
        {
            if (fields.GetFieldValue(name) is IHashlinkFieldObject fieldObject)
            {
                value = fieldObject;
                return true;
            }
        }
        catch
        {
            // 字段不存在时跳过。
        }

        return false;
    }

    // 在玩家主武器中找 Katana。
    private static Katana? FindMainKatana(Hero hero)
    {
        var mainWeapons = hero.weaponsManager?.mainWeapons;
        if (mainWeapons == null) return null;

        try
        {
            for (var i = 0; i < mainWeapons.length; i++)
            {
                if (mainWeapons.getDyn(i) is Katana katana && IsKatanaItem(katana.item))
                {
                    return katana;
                }
            }
        }
        catch (Exception ex)
        {
            ModEntry.DebugLog($"Find main Katana failed: {ex.GetType().Name}: {ex.Message}");
        }

        return null;
    }

    // Win32 键盘/鼠标状态。
    [DllImport("user32.dll", CharSet = CharSet.Auto, ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int vkey);

    // 当前右键是否按下。
    private static bool IsRightMouseDown()
    {
        return (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;
    }

    // 当前左键是否按下。
    private static bool IsLeftMouseDown()
    {
        return (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
    }

}
