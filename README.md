# EntityOverviewPlugin

基于 [Pulsar](https://github.com/SpaceGT/Pulsar) 的 Space Engineers 客户端插件，在 HUD 上显示全量实体概览、准星目标详情、运动轨迹追踪等调试信息。

## 功能

### 实体列表
- 左上角 600×360 面板，实时扫描显示所有实体
- 七种筛选分类：全部/网格/角色/行星/小行星/浮游/其他
- 按距离从近到远自动排序
- 选中实体后右侧显示详细信息（ID、名称、坐标、距离、物理属性、所有者、网格方块/完好率/武装状态、角色生死/氧气/能量等）
- 网格武装检测：自动扫描方块定义子类型名（Turret/Launcher/Gun/Rocket/Missile/Artillery/Railgun/Mortar/Cannon）

### 准星目标
- 准星对准实体时屏幕中央右侧自动弹出信息面板
- 始终运行，无需开启 UI

### ESP 视觉增强（T 键开关）
- 实体名称、距离、速度标签投影到屏幕位置
- ⚠ 标记敌对武装网格
- 十字标记（12px）
- 运动轨迹线：60 帧（≈3秒）位置历史，渐变色（alpha 0.3→1.0），3px 粗描边
- 颜色编码：

| 类型 | 颜色 |
|---|---|
| 网格（友好/无武装） | 绿 |
| 网格（敌对武装） | 红 |
| 角色 | 青 |
| 行星 | 橙 |
| 小行星/体素 | 棕 |
| 浮游物 | 金 |
| 高速弹丸 >500m/s | 绿(友)/红(敌) |
| 其他 | 紫 |

## 快捷键

| 键 | 功能 |
|---|---|
| **R** | 开关主 UI 面板 |
| **T** | 开关视觉增强（ESP 标签、轨迹线） |
| **小键盘 1-7** | 直接切换筛选标签 |
| **← / →** | 循环切换筛选标签 |
| **↑ / ↓** | 实体列表中上下选择 |
| **Esc** | 取消选中实体 / 关闭面板 |
| **鼠标左键** | 点击标签切换 / 选择实体 / 取消选中 |

## 项目结构

```
EntityOverviewPlugin/
├── Plugin.cs                    # 插件主代码
├── EntityOverviewPlugin.csproj  # 项目文件（自动搜索 SE 路径）
├── Properties/
│   └── AssemblyInfo.cs          # 程序集信息
├── README.md                    # 本文件
└── bin/
    └── EntityOverviewPlugin.dll # 编译输出
```

## 安装

### 前置条件
1. Steam 上安装 [Space Engineers](https://store.steampowered.com/app/244850)
2. 下载 [Pulsar](https://github.com/SpaceGT/Pulsar/releases)（当前使用 v2.2.0 Legacy）

### 部署步骤
1. 编译插件或下载 Release 的 `EntityOverviewPlugin.dll`
2. 将 `EntityOverviewPlugin.dll` 复制到 Pulsar 插件目录，如：
   ```
   E:\Pulsar-v2.2.0\Legacy\Local\
   ```
3. 确认 Pulsar Profile（`Profiles\Current.xml`）包含该插件：
   ```xml
   <Plugin>EntityOverviewPlugin.dll</Plugin>
   ```
4. 通过 `Pulsar.exe` 启动游戏

### 构建
```bash
dotnet build
```
要求通过 Steam 安装了 Space Engineers。依赖的 DLL 引用路径自动检测：
`%ProgramFiles(x86)%\Steam\steamapps\common\SpaceEngineers\Bin64\`

若自动检测失败，在 `.csproj` 中手动设置 `SE_Base`：
```xml
<SE_Base>D:\SteamLibrary\steamapps\common\SpaceEngineers</SE_Base>
```

## 架构说明

### 生命周期管理
- 插件仅在游戏中（`Session?.Camera != null`）时挂载 `MyScreenManager.EndOfDraw` 回调
- 返回主菜单时自动卸载回调并重置所有状态，避免无谓的性能损耗和渲染干扰
- 主界面下插件完全无侵入（无 hook、无输入轮询、无异常抛出）

### 渲染管线
每帧 `OnDraw` 执行顺序：
1. 更新屏幕尺寸缓存
2. `DrawCrosshairTarget` — 始终运行，准星目标检测 + 信息面板
3. `DrawUI` — 仅 UI 可见时，绘制左上角主面板
4. `DrawEspOverlay` — 仅 ESP 开启时，绘制标签 + 十字 + 轨迹

### 实体扫描
- 每 3 帧执行一次 `ScanNow`（≈每秒 20 次）
- `MyAPIGateway.Entities.GetEntities` 获取全量实体
- 自动过滤坐标原点附近的无名系统对象
- 武装网格检测：遍历网格方块，匹配 SubtypeName 关键词
- 位置历史：仅记录速度 >5 m/s 的运动实体，自动清理停止/消失的实体

## 兼容性说明
- `MyProjectiles.Static` API 计数始终返回 0（SE 引擎限制）
- WeaponCore 子弹使用普通 C# 对象，非 `MyEntity` 子类，无法通过实体 API 检测
- 高速 (>500m/s) 且拥有者的模组实体可作为弹丸代理检测
- 网格武装检测基于方块 SubtypeName 字符串匹配
