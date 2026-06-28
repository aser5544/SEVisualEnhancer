# SEVisualEnhancer

基于 [Pulsar](https://github.com/SpaceGT/Pulsar) 的 Space Engineers 客户端插件，提供实体浏览器、准星目标详情、ESP 视觉增强、WeaponCore 弹道追踪等功能。

## 功能

### 实体浏览器 (R 键)
- 左上角 600×360 面板，实时扫描显示所有实体
- 七种筛选分类：全部/网格/角色/行星/体素/浮游/其他
- 支持多选筛选（小键盘 1-7）和单选切换（←→）
- 按距离从近到远自动排序
- 选中实体后右侧显示详细信息：
  - 基本信息：ID、名称、类型、坐标、距离、场景状态
  - 物理信息：质量、速度
  - 所有者信息：归属关系（自己/友方/盟友/敌方/中立/未知）
  - 阵营信息：所属阵营名称和标签
  - 网格专属：静态状态、尺寸、方块数、完好率、武装检测
  - 角色专属：死亡/玩家/机器人状态、氧气/能量/质量/移动状态

### 准星目标信息
- 准星对准实体时屏幕中央右侧自动弹出信息面板
- 始终运行，无需开启 UI 面板
- 显示完整实体详情（与选中实体相同）

### ESP 视觉增强 (T 键)
- 实体名称、距离、速度标签投影到屏幕位置
- ⚠ 标记敌对武装网格
- 十字标记（12px）
- 运动轨迹线：60 帧（≈3秒）位置历史，渐变色（alpha 0.3→1.0），3px 粗描边
- 颜色编码（基于阵营关系）：

| 关系 | 颜色 | 说明 |
|------|------|------|
| 友方 (Friends) | 绿色 | 同阵营成员 |
| 盟友 (Allies) | 浅绿色 | 结盟阵营 |
| 敌方 (Enemies) | 红色 | 敌对阵营 |
| 中立 (Neutral) | 黄色 | 无阵营关系 |
| 行星 | 橙色 | 不受阵营影响 |
| 小行星/体素 | 棕色 | 不受阵营影响 |
| 浮游物 | 金色 | 不受阵营影响 |

- 实体标记形状：

| 类型 | 标记 | 说明 |
|------|------|------|
| 网格 | ◇ 菱形 | MyCubeGrid |
| 角色 | ○ 圆形 | IMyCharacter |
| 行星 | ◎ 同心圆 | MyPlanet |
| 体素 | △ 三角形 | MyVoxelBase |
| 浮游物 | ✦ 星形 | MyFloatingObject |
| 其他 | + 十字 | 未分类实体 |

### WeaponCore 弹道追踪 (B 键)
- 集成 WeaponCore API，追踪智能弹道（制导导弹）
- 弹道当前位置标记（箭头形状）
- 速度方向线（短线段显示飞行方向）
- 位置历史轨迹（渐变线）
- 弹药类型标签
- 阵营颜色编码：青色=友方，黄色=敌方
- 状态指示：显示 WeaponCore 连接状态

### 所有者与阵营检测
- 网格：通过 `BigOwners[0]` 获取所有者
- 角色：通过 `IdentityId` 或玩家对比获取
- 本地玩家角色显示"自己"而非"未知"
- 阵营关系检测：使用 `MyRelationsBetweenFactions` 枚举

### 武装网格检测
- 自动扫描网格方块定义子类型名
- 检测关键词：Turret/Launcher/Gun/Rocket/Missile/Artillery/Railgun/Mortar/Cannon
- 敌对武装网格在列表和 ESP 中显示 ⚠ 警告标记

## 快捷键

| 键 | 功能 |
|---|---|
| **R** | 开关主 UI 面板 |
| **T** | 开关视觉增强（ESP 标签、轨迹线） |
| **B** | 开关 WeaponCore 弹道显示 |
| **小键盘 1-7** | 多选筛选标签（切换选中/取消） |
| **← / →** | 单选模式，循环切换筛选标签 |
| **↑ / ↓** | 实体列表中上下选择（循环滚动） |
| **Esc** | 取消选中实体 / 再按关闭面板 |
| **鼠标左键** | 点击标签切换 / 选择实体 / 取消选中 |

## 项目结构

```
SEVisualEnhancer/
├── Plugin.cs                    # 插件主代码（1517行）
├── SEVisualEnhancer.csproj      # 项目文件（自动搜索 SE 路径）
├── SEVisualEnhancer.slnx        # 解决方案文件
├── Properties/
│   └── AssemblyInfo.cs          # 程序集信息
├── README.md                    # 本文件
└── bin/
    └── SEVisualEnhancer.dll     # 编译输出
```

## 安装

### 前置条件
1. Steam 上安装 [Space Engineers](https://store.steampowered.com/app/244850)
2. 下载 [Pulsar](https://github.com/SpaceGT/Pulsar/releases)（当前使用 v2.2.0 Legacy）
3. （可选）安装 [WeaponCore](https://steamcommunity.com/workshop/filedetails/?id=3154371364) 以启用弹道追踪功能

### 部署步骤
1. 编译插件或下载 Release 的 `SEVisualEnhancer.dll`
2. 将 `SEVisualEnhancer.dll` 复制到 Pulsar 插件目录，如：
   ```
   E:\Pulsar-v2.2.0\Legacy\Local\
   ```
3. 确认 Pulsar Profile（`Profiles\Current.xml`）包含该插件：
   ```xml
   <Plugin>SEVisualEnhancer.dll</Plugin>
   ```
4. 通过 `Pulsar.exe` 启动游戏

### 构建
```bash
dotnet build
```
要求通过 Steam 安装了 Space Engineers。依赖的 DLL 引用路径自动检测：
- `C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers`
- `C:\Program Files\Steam\steamapps\common\SpaceEngineers`
- `D:\SteamLibrary\steamapps\common\SpaceEngineers`
- `E:\SteamLibrary\steamapps\common\SpaceEngineers`
- `E:\Program Files\Steam\steamapps\common\SpaceEngineers`

若自动检测失败，在 `.csproj` 中手动设置 `SE_Base`：
```xml
<SE_Base>D:\SteamLibrary\steamapps\common\SpaceEngineers</SE_Base>
```

## 架构说明

### 生命周期管理
- 插件仅在游戏中（`Session?.Camera != null`）时挂载 `MyScreenManager.EndOfDraw` 回调
- 返回主菜单时自动卸载回调并重置所有状态（包括 WeaponCore API 状态）
- 主界面下插件完全无侵入（无 hook、无输入轮询、无异常抛出）

### 渲染管线
每帧 `OnDraw` 执行顺序：
1. 更新屏幕尺寸缓存
2. `DrawCrosshairTarget` — 始终运行，准星目标检测 + 信息面板
3. `DrawUI` — 仅 UI 可见时，绘制左上角主面板
4. `DrawEspOverlay` — 仅 ESP 开启时，绘制标签 + 十字 + 轨迹
5. `DrawWcProjectiles` — 仅弹道显示开启时，绘制 WeaponCore 弹道

### 实体扫描
- 每 3 帧执行一次 `ScanNow`（≈每秒 20 次）
- `MyAPIGateway.Entities.GetEntities` 获取全量实体
- 自动过滤系统内部对象（ProxyAntenna、坐标原点附近的无名对象）
- 武装网格检测：遍历网格方块，匹配 SubtypeName 关键词
- 位置历史：仅记录速度 >5 m/s 的运动实体，自动清理停止/消失的实体

### WeaponCore API 集成
- 使用消息通道 `67549756549` 与 WeaponCore 通信
- 通过反射调用避免编译时依赖
- 注册 `RegisterProjectileAdded` 回调接收弹道创建事件
- 每 2 帧轮询 `GetAllSmartProjectiles` 获取智能弹道列表
- 使用 `GetProjectileState` 获取弹道详细状态（速度、弹药名、目标等）
- 弹道历史记录最多 30 帧

### 阵营关系系统
- 使用 `MyAPIGateway.Session.Factions.GetRelationBetweenFactions` 获取阵营关系
- 支持四种关系：Friends（友方）、Allies（盟友）、Enemies（敌方）、Neutral（中立）
- 本地玩家角色特殊处理，显示"自己"
- 所有者检测：网格使用 `BigOwners`，角色使用 `IdentityId`

## 兼容性说明
- `MyProjectiles.Static` API 计数始终返回 0（SE 引擎限制）
- WeaponCore 子弹使用普通 C# 对象，非 `MyEntity` 子类，无法通过实体 API 检测
- 高速 (>500m/s) 且拥有者的模组实体可作为弹丸代理检测
- 网格武装检测基于方块 SubtypeName 字符串匹配
- WeaponCore API 仅暴露 `GetAllSmartProjectiles` 用于智能/制导导弹；普通弹药无批量 API

## 版本历史

### v1.0.0
- 初始版本
- 实体浏览器 UI
- 准星目标信息
- ESP 视觉增强
- 武装网格检测

### v1.1.0
- 添加 WeaponCore 弹道追踪
- 阵营关系颜色编码
- 所有者检测改进（网格使用 BigOwners，角色使用 IdentityId）
- 本地玩家角色显示"自己"
- 多选筛选支持
- 过滤 ProxyAntenna 系统实体
