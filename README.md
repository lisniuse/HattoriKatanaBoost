# Hattori's Katana Boost

`[DCCM] 服部武士刀增强 / Hattori Katana: Parry Edition`

Dead Cells Core Modding / DCCM mod for enhancing the original Katana.

Steam Workshop: https://steamcommunity.com/sharedfiles/filedetails/?id=3741982147

## Features

- Faster normal attack speed for Hattori's Katana.
- Left-click attack followed by right click instantly releases the Katana dash slash.
- Right click alone opens a brief parry window. A successful parry blocks damage and clears some projectiles and delayed poison.
- Optional startup legendary Katana with full random affixes.
- Attack speed, parry, instant dash slash, and startup weapon can each be enabled or disabled in the mod settings menu.
- Chinese and English UI text supported.

## 功能

- 提升服部的武士刀普通攻击速度。
- 左键普攻后接右键，可以瞬发武士刀冲刺斩。
- 单独按右键可以开启短暂弹反窗口，成功时抵消伤害，并清理部分投掷物和延迟毒伤。
- 可选开局生成一把金色品质、满随机词条的武士刀。
- 攻速、弹反、瞬发冲刺斩、开局武器都可以在 MOD 设置界面中单独开启或关闭。
- 支持中文和英文显示。

## Build

From the Dead Cells install/workspace root:

```powershell
$env:DCCM_MDK_ROOT = (Resolve-Path .\dev\core\mdk\bin).Path
$env:DCCM_ROOT = (Resolve-Path .\coremod).Path + "\"
dotnet build .\dev\HattoriKatanaBoost\HattoriKatanaBoost.csproj -v:minimal
```

The project uses `AutoInstallMod=true`, so a successful build installs the mod into the local Core Modding mod directory.

## License

MIT
