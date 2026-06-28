using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Planet;
using Sandbox.Graphics;
using Sandbox.Graphics.GUI;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Input;
using VRage.ModAPI;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace SEVisualEnhancer
{
    // 筛选类型枚举，对应顶部的标签页
    public enum FilterType { All, Grid, Character, Planet, Voxel, Floating, Other, _Count }

    // 客户端插件主类，通过 Pulsar 加载
    public class SEVisualEnhancer : IPlugin
    {
        // ========== UI 布局常量（左上角定位，600×360 面板） ==========
        private const float UI_X = 10f, UI_Y = 10f, UI_W = 600f, UI_H = 360f;
        private const float TitleH = 24f, TabH = 22f, LeftW = UI_W * 0.48f, Lh = 12f;
        // 位置历史最大帧数（≈3 秒 @60fps）
        private const int MaxHistory = 60;

        // ========== 静态 UI 资源 ==========
        // 筛选标签名称（中文）
        private static readonly string[] FilterNames = { "全部", "网格", "角色", "行星", "体素", "浮游", "其他" };
        // 标签栏颜色：激活 / 背景
        private static readonly Color TabActive = new Color(60, 100, 180, 220);
        private static readonly Color TabBg = new Color(20, 20, 30, 200);

        // Owner 反射缓存，避免每帧对同类型实体重复调用 GetProperty/GetField
        private static readonly Dictionary<Type, PropertyInfo> _ownerPropCache = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, FieldInfo> _ownerFieldCache = new Dictionary<Type, FieldInfo>();

        // ========== 运行时状态 ==========
        private bool _hooked;          // EndOfDraw 是否已挂载
        private bool _inGame;          // 当前是否在游戏中（Session?.Camera != null）
        private bool _uiVisible;       // UI 面板是否显示
        private bool _espEnabled;      // 视觉增强开关（T 键）
        private bool _wcProjEnabled;   // WeaponCore 弹道显示开关（B 键）
        private int _tick;             // 帧计数器，用于每隔几帧扫描一次

        // ========== UI 交互状态 ==========
        private HashSet<FilterType> _selectedFilters = new HashSet<FilterType> { FilterType.All }; // 多选筛选标签
        private int _scroll;           // 列表滚动偏移
        private int _selIndex = -1;    // 当前选中的实体索引
        private IMyEntity _selected;   // 当前选中的实体对象
        private Vector2 _mousePos;     // 鼠标在屏幕上的位置
        private float _sw, _sh;        // 屏幕宽高缓存

        // ========== 数据缓存 ==========
        // 存储扫描到的所有实体（去重用 HashSet）
        private readonly HashSet<IMyEntity> _allEntities = new HashSet<IMyEntity>();
        // 当前筛选后要显示的实体列表
        private readonly List<IMyEntity> _display = new List<IMyEntity>();
        // 缓存准星目标，避免每帧全量搜索
        private IMyEntity _crosshairTarget;
        private bool _needTargetScan;  // 是否需要重新扫描准星目标
        // 武装网格缓存（EntityId → 是否有武器），每次扫描时更新
        private readonly HashSet<long> _armedGridIds = new HashSet<long>();
        // 位置历史记录（EntityId → 最近 MaxHistory 个位置），用于绘制运动轨迹
        private readonly Dictionary<long, List<Vector3D>> _posHistory = new Dictionary<long, List<Vector3D>>();
        // 复用 StringBuilder 避免频繁分配 GC
        private readonly StringBuilder _sb = new StringBuilder(4096);

        // ========== WeaponCore API 集成 ==========
        private const long WcApiChannel = 67549756549;
        private bool _wcApiReady;               // WeaponCore API 是否已就绪
        private int _wcApiTicks;                // API 初始化帧计数器
        private int _wcPollTick;                // 弹道轮询帧计数器
        private IReadOnlyDictionary<string, Delegate> _wcApiDict;  // API 委托字典

        // 弹道数据：ProjectileId → ProjectileData
        private readonly Dictionary<ulong, WcProjectileData> _wcProjectiles = new Dictionary<ulong, WcProjectileData>();
        // 弹道绘制历史：ProjectileId → 最近 N 个位置
        private readonly Dictionary<long, List<Vector3D>> _wcProjHistory = new Dictionary<long, List<Vector3D>>();
        private const int WcMaxHistory = 30;
        private const int WcPollInterval = 2;    // 每 N 帧轮询一次弹道

        // ========== 弹道追踪（RegisterProjectileAdded 方式） ==========
        private HashSet<ulong> _wcAllProjIds = new HashSet<ulong>();       // 所有弹道 ID（智能+非智能）
        private Delegate _projAddedDelegate;                               // RegisterProjectileAdded 回调引用
        private bool _projAddedRegistered;                                 // 是否已注册回调

        // ========== IPlugin 接口实现 ==========

        // IPlugin 初始化入口，游戏加载插件时调用
        public void Init(object gameInstance)
        {
            MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: Init");
        }

        // IPlugin 每帧更新，负责输入处理和定时扫描
        public void Update()
        {
            try
            {
                // 检测当前是否在游戏中（Session 存在且 Camera 可用）
                bool hasSession = MyAPIGateway.Session?.Camera != null;

                // 当游戏/菜单状态发生变化时，挂载或卸载 EndOfDraw 回调
                if (hasSession != _inGame)
                {
                    _inGame = hasSession;
                    if (_inGame)
                    {
                        // 进入游戏：挂载渲染回调
                        if (!_hooked)
                        {
                            MyScreenManager.EndOfDraw += OnDraw;
                            _hooked = true;
                        }
                    }
                    else
                    {
                        // 回到主菜单：卸载回调并重置所有状态
                        if (_hooked)
                        {
                            MyScreenManager.EndOfDraw -= OnDraw;
                            _hooked = false;
                        }
                        _uiVisible = false;
                        _espEnabled = false;
                        _wcProjEnabled = false;
                        _crosshairTarget = null;
                        _allEntities.Clear();
                        _display.Clear();
                        _posHistory.Clear();
                        _armedGridIds.Clear();
                        _selected = null;
                        _selIndex = -1;
                        _scroll = 0;
            // 清理 WeaponCore 状态
            _wcApiReady = false;
            _wcApiTicks = 0;
            _wcPollTick = 0;
            _wcApiDict = null;
            _wcProjectiles.Clear();
            _wcProjHistory.Clear();
            _wcAllProjIds.Clear();
            _projAddedRegistered = false;
                    }
                }

                // 不在游戏中时不做任何处理
                if (!_inGame) return;

                // 尝试初始化 WeaponCore API
                TryInitWcApi();

                // 缓存屏幕尺寸和鼠标位置供绘制使用
                _sw = MyAPIGateway.Session.Camera.ViewportSize.X;
                _sh = MyAPIGateway.Session.Camera.ViewportSize.Y;
                _mousePos = MyAPIGateway.Input.GetMousePosition();

                // 处理键盘输入（R/T/小键盘/方向键/Esc）
                HandleKeys();

                // 每隔 3 帧执行一次全量扫描
                _tick++;
                if (_tick >= 3)
                {
                    _tick = 0;
                    ScanNow();
                }

                // 轮询 WeaponCore 弹道数据
                PollWcProjectiles();

                // UI 隐藏时不处理鼠标点击
                if (!_uiVisible) return;
                HandleMouse();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer Upd: " + ex);
            }
        }

        // IPlugin 卸载时清理资源
        public void Dispose()
        {
            if (_hooked)
            {
                try { MyScreenManager.EndOfDraw -= OnDraw; }
                catch { }
                _hooked = false;
            }
            // 注销 WeaponCore API 消息处理器
            try
            {
                if (_registerMsgHandler != null)
                {
                    var unregMethod = MyAPIGateway.Utilities.GetType().GetMethod("UnregisterMessageHandler",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (unregMethod != null && _onWcApiMsgDelegate != null)
                        unregMethod.Invoke(MyAPIGateway.Utilities, new object[] { WcApiChannel, _onWcApiMsgDelegate });
                }
            }
            catch { }
            _wcProjectiles.Clear();
            _wcProjHistory.Clear();
        }

        // ========== WeaponCore API 初始化与轮询 = ==========

        // 弹道数据结构
        private struct WcProjectileData
        {
            public Vector3D Position;
            public Vector3D Velocity;
            public int Age;
            public long FactionId;
            public string AmmoName;
            public long TargetId;
            public long WeaponId;
        }

        // WeaponCore API 消息回调
        private void OnWcApiMessage(object obj)
        {
            MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 收到消息回调, 类型=" + (obj?.GetType()?.FullName ?? "null"));
            if (obj is IReadOnlyDictionary<string, Delegate> apiDict)
            {
                _wcApiDict = apiDict;
                _wcApiReady = true;
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] API就绪, 共" + apiDict.Count + "个方法");
                MyAPIGateway.Utilities.ShowNotification("[SEVisualEnhancer] WeaponCore API 已连接 (" + apiDict.Count + " methods)", 3000);

                // 注册 RegisterProjectileAdded 回调，接收所有弹道
                RegisterProjectileAddedCallback();
            }
            else
            {
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 消息类型不匹配, 期望IReadOnlyDictionary<string,Delegate>");
            }
        }

        // 注册 RegisterProjectileAdded 回调
        private void RegisterProjectileAddedCallback()
        {
            if (_projAddedRegistered || _wcApiDict == null) return;
            try
            {
                if (!_wcApiDict.TryGetValue("RegisterProjectileAdded", out var del)) return;
                Action<Vector3, float> cb = OnProjectileAdded;
                _projAddedDelegate = cb;
                var action = del as Action<Action<Vector3, float>>;
                if (action != null)
                {
                    action(cb);
                    _projAddedRegistered = true;
                    MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 已注册 RegisterProjectileAdded 回调");
                }
                else
                {
                    // fallback: 反射调用
                    del.GetType().GetMethod("Invoke").Invoke(del, new object[] { cb });
                    _projAddedRegistered = true;
                    MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 已注册 RegisterProjectileAdded 回调 (反射)");
                }
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] RegisterProjectileAdded注册失败: " + ex.Message);
            }
        }

        // 弹道创建回调：所有弹道（智能+非智能）创建时触发
        private void OnProjectileAdded(Vector3 position, float health)
        {
            // 这个回调只通知有新弹道产生，但没有弹道 ID
            // 我们记录一下用于诊断
        }

        // 反射缓存
        private MethodInfo _registerMsgHandler;
        private MethodInfo _sendModMsg;
        private Delegate _onWcApiMsgDelegate;

        // 尝试初始化 WeaponCore API（反射调用避免编译时依赖）
        private void TryInitWcApi()
        {
            if (_wcApiReady) return;
            _wcApiTicks++;
            if (_wcApiTicks < 60) return;
            _wcApiTicks = 0;

            try
            {
                var utilType = MyAPIGateway.Utilities.GetType();
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] utilType=" + utilType.FullName);

                // 列出 IMyUtilities 上所有公开方法（用于诊断）
                var allMethods = utilType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                var msgMethods = new List<string>();
                foreach (var m in allMethods)
                    if (m.Name.Contains("Message") || m.Name.Contains("Mod"))
                        msgMethods.Add(m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")");
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] message-related methods: " + (msgMethods.Count > 0 ? string.Join("; ", msgMethods) : "NONE"));

                if (_registerMsgHandler == null)
                    _registerMsgHandler = utilType.GetMethod("RegisterMessageHandler",
                        BindingFlags.Public | BindingFlags.Instance);
                if (_sendModMsg == null)
                    _sendModMsg = utilType.GetMethod("SendModMessage",
                        BindingFlags.Public | BindingFlags.Instance);

                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] RegisterMessageHandler=" + (_registerMsgHandler != null ? "OK" : "NULL")
                    + " SendModMessage=" + (_sendModMsg != null ? "OK" : "NULL"));

                if (_registerMsgHandler != null && _sendModMsg != null)
                {
                    Action<object> handler = OnWcApiMessage;
                    _onWcApiMsgDelegate = handler;
                    _registerMsgHandler.Invoke(MyAPIGateway.Utilities, new object[] { WcApiChannel, handler });
                    _sendModMsg.Invoke(MyAPIGateway.Utilities, new object[] { WcApiChannel, "ApiEndpointRequest" });
                    MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 注册消息处理器并发送请求, channel=" + WcApiChannel);
                }
                else
                {
                    MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 无法获取消息API方法, 跳过WeaponCore集成");
                }
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] 初始化异常: " + ex);
            }
        }

        // 每帧轮询 WeaponCore 弹道
        private void PollWcProjectiles()
        {
            if (!_wcApiReady || _wcApiDict == null) return;
            _wcPollTick++;
            if (_wcPollTick < WcPollInterval) return;
            _wcPollTick = 0;

            try
            {
                var activeIds = new HashSet<ulong>();

                // 智能弹药（GetAllSmartProjectiles）
                if (_wcApiDict.TryGetValue("GetAllSmartProjectiles", out var del))
                {
                    var smartList = new List<MyTuple<ulong, Vector3D, int, long>>();
                    bool ok = false;
                    try
                    {
                        var action = del as Action<ICollection<MyTuple<ulong, Vector3D, int, long>>>;
                        if (action != null) { action(smartList); ok = true; }
                    }
                    catch { }
                    if (!ok)
                    {
                        try { del.GetType().GetMethod("Invoke").Invoke(del, new object[] { smartList }); ok = true; }
                        catch (Exception ex) { MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] SmartProj Invoke失败: " + ex.Message); }
                    }

                    if (ok)
                    {
                        foreach (var tuple in smartList)
                        {
                            ulong id = tuple.Item1;
                            activeIds.Add(id);
                            UpdateWcProjectile(id, tuple.Item2, tuple.Item3, tuple.Item4);
                        }
                    }
                }

                // 清理已消失的弹道
                var deadIds = new List<ulong>();
                foreach (var kv in _wcProjectiles)
                    if (!activeIds.Contains(kv.Key)) deadIds.Add(kv.Key);
                foreach (var id in deadIds)
                    _wcProjectiles.Remove(id);

                var expiredHistory = new List<long>();
                foreach (var kv in _wcProjHistory)
                    if (!_wcProjectiles.ContainsKey((ulong)kv.Key) && kv.Value.Count >= WcMaxHistory)
                        expiredHistory.Add(kv.Key);
                foreach (var id in expiredHistory)
                    _wcProjHistory.Remove(id);
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer: [WC] PollWcProjectiles异常: " + ex.Message);
            }
        }

        // 更新单个弹道数据
        private void UpdateWcProjectile(ulong id, Vector3D pos, int age, long fid)
        {
            var data = new WcProjectileData { Position = pos, Age = age, FactionId = fid };

            Func<ulong, MyTuple<Vector3D, Vector3D, float, float, long, string>> getState = null;
            if (_wcApiDict.TryGetValue("GetProjectileState", out var stateDel))
                getState = stateDel as Func<ulong, MyTuple<Vector3D, Vector3D, float, float, long, string>>;
            if (getState != null)
            {
                try
                {
                    var state = getState(id);
                    data.Velocity = state.Item2;
                    data.AmmoName = state.Item6;
                    data.TargetId = state.Item5;
                }
                catch { }
            }

            _wcProjectiles[id] = data;

            if (!_wcProjHistory.TryGetValue((long)id, out var hist))
            {
                hist = new List<Vector3D>(WcMaxHistory);
                _wcProjHistory[(long)id] = hist;
            }
            hist.Add(pos);
            while (hist.Count > WcMaxHistory) hist.RemoveAt(0);
        }

        // ========== 输入处理 ==========

        // 处理所有键盘输入
        private void HandleKeys()
        {
            var input = MyAPIGateway.Input;

            // R 键：开关主 UI 面板
            if (input.IsNewKeyPressed(MyKeys.R))
            {
                _uiVisible = !_uiVisible;
                MyAPIGateway.Utilities.ShowNotification(_uiVisible ? "ON" : "OFF", 1500);
                if (_uiVisible) ScanNow();
                return;
            }

            // T 键：开关视觉增强（ESP 标签、轨迹线）
            if (input.IsNewKeyPressed(MyKeys.T))
            {
                _espEnabled = !_espEnabled;
                MyAPIGateway.Utilities.ShowNotification(_espEnabled ? "视觉增强 ON" : "视觉增强 OFF", 1500);
                return;
            }

            // B 键：开关 WeaponCore 弹道显示
            if (input.IsNewKeyPressed(MyKeys.B))
            {
                _wcProjEnabled = !_wcProjEnabled;
                string status = _wcProjEnabled
                    ? ("弹道 ON" + (_wcApiReady ? " [WC已连接]" : " [WC未连接]"))
                    : "弹道 OFF";
                MyAPIGateway.Utilities.ShowNotification(status, 2000);
                return;
            }

            // 小键盘数字键 1-7：切换筛选标签选中/取消
            for (int i = 0; i < (int)FilterType._Count; i++)
            {
                if (input.IsNewKeyPressed((MyKeys)((int)MyKeys.NumPad1 + i)))
                {
                    var ft = (FilterType)i;
                    if (ft == FilterType.All)
                    {
                        // "全部"特殊处理：选中=全选，取消=清空
                        if (_selectedFilters.Contains(FilterType.All))
                            _selectedFilters.Clear();
                        else
                        {
                            _selectedFilters.Clear();
                            _selectedFilters.Add(FilterType.All);
                        }
                    }
                    else
                    {
                        // 切换选中/取消
                        if (_selectedFilters.Contains(ft))
                            _selectedFilters.Remove(ft);
                        else
                        {
                            _selectedFilters.Remove(FilterType.All);
                            _selectedFilters.Add(ft);
                        }
                        // 如果选中了所有类型，自动切换到"全部"
                        if (_selectedFilters.Count == (int)FilterType._Count - 1)
                        {
                            _selectedFilters.Clear();
                            _selectedFilters.Add(FilterType.All);
                        }
                    }
                    _scroll = 0; _selIndex = -1; _selected = null;
                    ApplyFilter();
                    return;
                }
            }

            // ← 键：单选模式，切换到上一个筛选标签
            if (input.IsNewKeyPressed(MyKeys.Left))
            {
                // 找到当前选中的第一个类型
                FilterType current = FilterType.All;
                foreach (var f in _selectedFilters)
                    if (f != FilterType.All) { current = f; break; }
                if (current == FilterType.All && _selectedFilters.Contains(FilterType.All))
                    current = FilterType.Other; // "全部"视为最后一个

                int idx = (int)current - 1;
                if (idx < 0) idx = (int)FilterType._Count - 1;
                _selectedFilters.Clear();
                _selectedFilters.Add((FilterType)idx);
                _scroll = 0; _selIndex = -1; _selected = null;
                ApplyFilter();
                return;
            }

            // → 键：单选模式，切换到下一个筛选标签
            if (input.IsNewKeyPressed(MyKeys.Right))
            {
                // 找到当前选中的第一个类型
                FilterType current = FilterType.All;
                foreach (var f in _selectedFilters)
                    if (f != FilterType.All) { current = f; break; }

                int idx = (int)current + 1;
                if (idx >= (int)FilterType._Count) idx = 0;
                _selectedFilters.Clear();
                _selectedFilters.Add((FilterType)idx);
                _scroll = 0; _selIndex = -1; _selected = null;
                ApplyFilter();
                return;
            }

            // ↑ 键：实体列表中向上选择（循环滚动）
            if (input.IsNewKeyPressed(MyKeys.Up) && _display.Count > 0)
            {
                _selIndex = _selIndex <= 0 ? _display.Count - 1 : _selIndex - 1;
                _selected = _display[_selIndex];
                if (_selIndex < _scroll) _scroll = _selIndex;
            }

            // ↓ 键：实体列表中向下选择（循环滚动）
            if (input.IsNewKeyPressed(MyKeys.Down) && _display.Count > 0)
            {
                _selIndex = _selIndex >= _display.Count - 1 ? 0 : _selIndex + 1;
                _selected = _display[_selIndex];
                int mv = (int)((UI_H - TitleH - TabH - 50f) / Lh) - 1;
                if (_selIndex >= _scroll + mv) _scroll = _selIndex - mv + 1;
            }

            // Esc 键：取消选中 → 再按一次关闭面板
            if (input.IsNewKeyPressed(MyKeys.Escape))
            {
                if (_selected != null) _selected = null;
                else _uiVisible = false;
            }
        }

        // 处理鼠标点击（标签页切换、扫描按钮、实体选择、取消选中）
        private void HandleMouse()
        {
            var input = MyAPIGateway.Input;
            if (!input.IsNewLeftMousePressed()) return;

            float mx = _mousePos.X;
            float my = _mousePos.Y;
            // 判断鼠标是否在 UI 面板范围内
            if (mx < UI_X || mx >= UI_X + UI_W || my < UI_Y || my >= UI_Y + UI_H) return;

            float rx = mx - UI_X;
            float ry = my - UI_Y;

            // 点击扫描按钮：手动触发一次扫描
            float btY = TitleH + TabH + 4;
            if (ry >= btY && ry < btY + 20 && rx > LeftW + 4 && rx < LeftW + 90)
            {
                ScanNow();
                MyAPIGateway.Utilities.ShowNotification("已扫描: " + _allEntities.Count, 2000);
                return;
            }

            // 点击实体列表区域：选择对应实体
            float listY = TitleH + TabH + 28;
            if (ry >= listY && rx < LeftW)
            {
                int idx = (int)((ry - listY) / Lh) + _scroll;
                if (idx >= 0 && idx < _display.Count)
                {
                    _selIndex = idx;
                    _selected = _display[idx];
                }
                return;
            }

            // 点击右侧空白区域：取消选中实体
            if (_selected != null && rx > LeftW + 4)
            {
                _selected = null;
                _selIndex = -1;
            }
        }

        // ========== 实体扫描与数据处理 ==========

        // 执行一次完整扫描：获取所有实体，过滤系统对象，检测武装网格
        private void ScanNow()
        {
            _allEntities.Clear();
            _armedGridIds.Clear();

            // 从游戏 API 获取当前所有实体
            try { MyAPIGateway.Entities.GetEntities(_allEntities); }
            catch { return; }

            // 过滤掉系统内部对象（ProxyAntenna、坐标原点附近的无名对象）
            _allEntities.RemoveWhere(e =>
            {
                try
                {
                    string typeName = e.GetType().Name;
                    if (typeName.Contains("ProxyAntenna")) return true;
                    return e.GetPosition().LengthSquared() < 1f && e.DisplayName == null;
                }
                catch { return true; }
            });

            // 检测每个网格是否装有武器（Turret/Launcher/Gun 等）
            foreach (var e in _allEntities)
            {
                if (e is MyCubeGrid grid && HasWeapons(grid))
                    _armedGridIds.Add(e.EntityId);
            }

            _needTargetScan = true;
            ApplyFilter();
            RecordPositions();
        }

        // 记录所有运动实体的位置历史，用于绘制曲线轨迹
        private void RecordPositions()
        {
            // 为每个正在运动（速度 > 5 m/s）的实体记录当前位置
            foreach (var e in _allEntities)
            {
                if (e.Physics?.Enabled == true && e.Physics.Speed > 5f)
                {
                    if (!_posHistory.TryGetValue(e.EntityId, out var list))
                    {
                        list = new List<Vector3D>(MaxHistory);
                        _posHistory[e.EntityId] = list;
                    }
                    try { list.Add(e.GetPosition()); } catch { }
                    // 超出最大帧数时移除最旧的记录
                    while (list.Count > MaxHistory) list.RemoveAt(0);
                }
            }

            // 清理已关闭或停止运动的实体历史记录
            var active = new HashSet<long>();
            foreach (var e in _allEntities)
                if (e.Physics?.Enabled == true && e.Physics.Speed > 5f)
                    active.Add(e.EntityId);

            var dead = new List<long>();
            foreach (var id in _posHistory.Keys)
                if (!active.Contains(id)) dead.Add(id);
            foreach (var id in dead) _posHistory.Remove(id);
        }

        // 根据当前筛选条件刷新显示列表，并按距离排序
        private void ApplyFilter()
        {
            _display.Clear();
            bool showAll = _selectedFilters.Contains(FilterType.All);
            foreach (var e in _allEntities)
            {
                if (showAll)
                {
                    _display.Add(e);
                }
                else
                {
                    // 匹配任意一个选中的类型
                    foreach (var f in _selectedFilters)
                    {
                        if (MatchFilter(e, f))
                        {
                            _display.Add(e);
                            break;
                        }
                    }
                }
            }

            // 按与摄像机的距离从近到远排序
            if (MyAPIGateway.Session?.Camera != null)
            {
                var camPos = MyAPIGateway.Session.Camera.Position;
                _display.Sort((a, b) =>
                    Vector3D.DistanceSquared(a.GetPosition(), camPos)
                        .CompareTo(Vector3D.DistanceSquared(b.GetPosition(), camPos)));
            }
        }

        // 判断实体是否匹配指定的筛选类型
        private static bool MatchFilter(IMyEntity e, FilterType f)
        {
            switch (f)
            {
                case FilterType.Grid: return e is MyCubeGrid;
                case FilterType.Character: return e is IMyCharacter;
                case FilterType.Planet: return e is MyPlanet || e.GetType().Name.Contains("Planet");
                case FilterType.Voxel: return e is MyVoxelBase;
                case FilterType.Floating: return e is MyFloatingObject;
                case FilterType.Other: return !(e is MyCubeGrid || e is IMyCharacter || e is MyPlanet || e.GetType().Name.Contains("Planet") || e is MyVoxelBase || e is MyFloatingObject);
                default: return true;
            }
        }

        // 判断网格是否包含武器类块（检查方块定义的 SubtypeName）
        private static bool HasWeapons(MyCubeGrid grid)
        {
            try
            {
                foreach (var block in grid.GetBlocks())
                {
                    string sid = block.BlockDefinition.Id.SubtypeName ?? "";
                    if (sid.Contains("Turret") || sid.Contains("Launcher") || sid.Contains("Gun") ||
                        sid.Contains("Rocket") || sid.Contains("Missile") || sid.Contains("Artillery") ||
                        sid.Contains("Railgun") || sid.Contains("Mortar") || sid.Contains("Cannon"))
                        return true;
                }
            }
            catch { }
            return false;
        }

        // ========== 渲染回调（EndOfDraw） ==========

        // EndOfDraw 回调，每帧在游戏 GUI 渲染完成后执行
        private void OnDraw()
        {
            try
            {
                var cam = MyAPIGateway.Session?.Camera;
                if (cam == null) return;

                // 同步屏幕尺寸缓存
                _sw = cam.ViewportSize.X;
                _sh = cam.ViewportSize.Y;

                // 始终绘制准星目标信息（即使 UI 隐藏）
                DrawCrosshairTarget(cam);
                if (!_uiVisible) return;

                // 绘制主 UI 面板
                DrawUI();
                // 绘制视觉增强覆盖层（ESP 标签 + 轨迹线）
                if (_espEnabled) DrawEspOverlay(cam);
                // 绘制 WeaponCore 弹道（独立于 ESP，由 B 键控制）
                DrawWcProjectiles(cam);
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole("SEVisualEnhancer Drw: " + ex);
            }
        }

        // ========== 准星目标检测与绘制 ==========

        // 在全量实体中查找距离屏幕中心最近的实体（准星瞄准目标）
        private void FindCrosshairTarget(IMyCamera cam)
        {
            _crosshairTarget = null;
            if (_allEntities.Count == 0) return;

            Vector2 center = new Vector2(_sw * 0.5f, _sh * 0.5f);
            float bestPx = 35f;  // 只检测距中心 35px 以内的实体

            foreach (var e in _allEntities)
            {
                try
                {
                    Vector3D pos = e.GetPosition();
                    Vector3D sp3 = cam.WorldToScreen(ref pos);
                    // 跳过在摄像机后方的实体
                    if (Vector3D.Dot(cam.WorldMatrix.Forward, pos - cam.Position) <= 0) continue;
                    float sx = (float)((sp3.X + 1.0) * 0.5 * _sw);
                    float sy = (float)((1.0 - sp3.Y) * 0.5 * _sh);
                    if (float.IsNaN(sx) || float.IsNaN(sy)) continue;
                    float dx = sx - center.X, dy = sy - center.Y;
                    float d = dx * dx + dy * dy;
                    if (d < bestPx * bestPx) { bestPx = (float)Math.Sqrt(d); _crosshairTarget = e; }
                }
                catch { }
            }
        }

        // 在屏幕中央右侧绘制准星对准实体的详细信息
        private void DrawCrosshairTarget(IMyCamera cam)
        {
            if (_allEntities.Count == 0) return;

            // 需要时重新搜索准星目标（扫描后或因目标失效）
            if (_needTargetScan || _crosshairTarget?.Closed != false || _crosshairTarget?.MarkedForClose != false)
            {
                FindCrosshairTarget(cam);
                _needTargetScan = false;
            }

            var best = _crosshairTarget;
            if (best == null) return;

            Vector2 center = new Vector2(_sw * 0.5f, _sh * 0.5f);
            float px = center.X + 50f;  // 屏幕中央偏右 50px
            float pw = 280f;
            var sb = _sb;
            sb.Clear();
            int lc = 0;  // 行计数器

            // 本地辅助函数：追加一行文本
            void AppLine(string s) { sb.Append(s).Append('\n'); lc++; }
            void AppFmt(string fmt, params object[] args) { sb.AppendFormat(fmt, args).Append('\n'); lc++; }

            // --- 基本信息 ---
            AppFmt("=== {0} ===", GetTypeCN(best));
            AppFmt("ID: {0}", best.EntityId);
            AppLine("名称: " + (best.DisplayName ?? "(无)"));
            AppLine("类型: " + best.GetType().Name);
            try { AppFmt("坐标: {0:F1}, {1:F1}, {2:F1}", best.GetPosition().X, best.GetPosition().Y, best.GetPosition().Z); }
            catch { AppLine("坐标: N/A"); }
            float dist = (float)Vector3D.Distance(best.GetPosition(), cam.Position);
            AppLine("距离: " + dist.ToString("F1") + "m");
            if (best.Parent != null) AppLine("父实体: " + GetTypeCN(best.Parent));
            AppLine("场景:" + (best.InScene ? "是" : "否") + " 可见:" + (best.Visible ? "是" : "否") + " 关闭:" + (best.Closed ? "是" : "否"));
            //if (best.HasInventory) AppLine("库存:" + best.InventoryCount + "槽");
            if (best.Physics != null)
                AppFmt("质量:{0:F1}kg 速度:{1:F1}m/s", best.Physics.Mass, best.Physics.Speed);

            // --- 所有者信息 ---
            long ownerId = GetOwnerId(best);
            {
                var player = MyAPIGateway.Session?.Player;
                bool isSelf = player != null && best is IMyCharacter && player.Character != null && best.EntityId == player.Character.EntityId;
                var relation = GetEntityRelation(best);
                string relText = isSelf ? "自己" :
                                 relation == MyRelationsBetweenFactions.Friends ? "友方" :
                                 relation == MyRelationsBetweenFactions.Allies ? "盟友" :
                                 relation == MyRelationsBetweenFactions.Enemies ? "敌方" :
                                 ownerId == 0 ? "未知" : "中立";
                AppLine("归属: " + relText + (ownerId != 0 ? " (ID:" + ownerId + ")" : ""));
            }

            // --- 阵营信息 ---
            long factionId = GetEntityFactionId(best);
            {
                string factionText = "未知";
                if (factionId != 0)
                {
                    try
                    {
                        var faction = MyAPIGateway.Session.Factions.TryGetFactionById(factionId);
                        if (faction != null)
                            factionText = faction.Name + " (" + faction.Tag + ")";
                    }
                    catch { }
                }
                AppLine("阵营: " + factionText);
            }

            // --- 网格专属信息 ---
            var grid = best as MyCubeGrid;
            if (grid != null)
            {
                int bc = 0;
                try { bc = grid.GetBlocks().Count; } catch { }
                AppLine("静态:" + (grid.IsStatic ? "是" : "否") + " 尺寸:" + grid.GridSizeEnum + " 方块:" + bc);
                AppLine("武装: " + (_armedGridIds.Contains(best.EntityId) ? "是⚠" : "否"));
            }

            // --- 角色专属信息 ---
            var chara = best as IMyCharacter;
            if (chara != null)
            {
                AppLine("死亡:" + (chara.IsDead ? "是" : "否") + " 玩家:" + (chara.IsPlayer ? "是" : "否") + " 机器人:" + (chara.IsBot ? "是" : "否"));
                AppFmt("氧气:{0:P1} 能量:{1:P1} 质量:{2:F1}kg 移动:{3}", chara.OxygenLevel, chara.SuitEnergyLevel, chara.CurrentMass, chara.CurrentMovementState);
            }

            // --- 绘制信息面板 ---
            float lh2 = 11f;
            float ph = lc * lh2 + 16f;
            float py = center.Y - ph * 0.5f;
            FillRect(px, py, pw, ph, new Color(10, 10, 15, 180));
            DrawText(sb.ToString(), px + 8, py + 6, Color.White, 0.5f);
        }

        // ========== UI 面板绘制 ==========

        // 绘制左上角主 UI 面板（标题栏、标签页、实体列表、详情区）
        private void DrawUI()
        {
            float ox = UI_X, oy = UI_Y, w = UI_W, h = UI_H;
            float tw = w / (int)FilterType._Count;
            float btY = oy + TitleH + TabH + 4;
            float listY = oy + TitleH + TabH + 28;
            float listH = h - listY - 8;

            // --- 面板背景和标题栏 ---
            FillRect(ox, oy, w, h, new Color(10, 10, 15, 200));
            FillRect(ox, oy, w, TitleH, new Color(30, 30, 40, 220));
            DrawText("实体浏览器 [R] [小键盘1-7多选筛选] [←→切换筛选] [T视觉增强] [↑↓选择] [Esc]", ox + 6, oy + 3, Color.White, 0.7f);

            // --- 统计各类型实体数量 ---
            int[] counts = new int[(int)FilterType._Count];
            foreach (var e in _allEntities)
            {
                if (e is MyCubeGrid) counts[1]++;
                else if (e is IMyCharacter) counts[2]++;
                else if (e is MyPlanet || e.GetType().Name.Contains("Planet")) counts[3]++;
                else if (e is MyVoxelBase) counts[4]++;
                else if (e is MyFloatingObject) counts[5]++;
                else counts[6]++;
            }
            counts[0] = _allEntities.Count;

            // --- 绘制筛选标签页 ---
            for (int i = 0; i < (int)FilterType._Count; i++)
            {
                var ft = (FilterType)i;
                bool selected = _selectedFilters.Contains(ft);
                bool showAll = _selectedFilters.Contains(FilterType.All);
                bool active = showAll || selected;
                FillRect(ox + i * tw, oy + TitleH, tw - 1, TabH, active ? TabActive : TabBg);
                _sb.Clear();
                if (active) _sb.Append("✓");
                _sb.Append(FilterNames[i]).Append('(').Append(counts[i]).Append(')');
                DrawText(_sb.ToString(), ox + i * tw + 3, oy + TitleH + 2, active ? Color.White : new Color(180, 180, 200), 0.55f);
            }

            // --- 扫描按钮和状态信息 ---
            FillRect(ox + LeftW + 4, btY, 80, 18, new Color(40, 70, 120, 200));
            DrawText("[扫描]", ox + LeftW + 18, btY + 1, Color.White, 0.6f);
            string status = "总数:" + _allEntities.Count + (_espEnabled ? " 视觉增强:ON" : " 视觉增强:OFF");
            DrawText(status, ox + LeftW + 90, btY + 1, _espEnabled ? Color.LimeGreen : new Color(180, 180, 200), 0.55f);

            // --- 列表和详情区域背景 ---
            FillRect(ox, listY, LeftW, listH, new Color(15, 15, 25, 180));
            FillRect(ox + LeftW + 4, listY, w - LeftW - 4, listH, new Color(10, 10, 15, 180));

            // --- 绘制实体列表（显示在当前可见行范围内的实体） ---
            int maxV = (int)(listH / Lh);
            for (int i = 0; i < maxV && _scroll + i < _display.Count; i++)
            {
                var e = _display[_scroll + i];
                float iy = listY + i * Lh;
                bool sel = _selected != null && _selected.EntityId == e.EntityId;
                if (sel) FillRect(ox, iy, LeftW, Lh, new Color(50, 70, 120, 200));
                float dist = (float)Vector3D.Distance(e.GetPosition(), MyAPIGateway.Session.Camera.Position);
                _sb.Clear();
                if (e is MyCubeGrid && _armedGridIds.Contains(e.EntityId) && !IsFriendly(e)) _sb.Append("⚠");
                _sb.Append('#').Append(_scroll + i + 1).Append(' ');
                _sb.Append(GetTypeCN(e)).Append(' ').Append(dist.ToString("F0")).Append('m');
                DrawText(_sb.ToString(), ox + 4, iy + 1, sel ? Color.Yellow : Color.White, 0.55f);
            }

            // --- 右侧详情区 ---
            if (_selected != null)
                DrawDetails(_selected, ox + LeftW + 10, listY + 4);
            else
                DrawText("选择实体查看详情", ox + LeftW + 10, listY + 4, new Color(180, 180, 200), 0.6f);
        }

        // 在右侧详情区绘制选中实体的完整信息
        private void DrawDetails(IMyEntity e, float x, float y)
        {
            var sb = _sb;
            sb.Clear();
            sb.AppendFormat("=== {0} ===\n", GetTypeCN(e));
            sb.AppendFormat("ID: {0}\n", e.EntityId);
            sb.AppendFormat("名称: {0}\n", e.DisplayName ?? "(无)");
            sb.AppendFormat("类型: {0}\n", e.GetType().Name);
            try { sb.AppendFormat("坐标: {0:F1}, {1:F1}, {2:F1}\n", e.GetPosition().X, e.GetPosition().Y, e.GetPosition().Z); }
            catch { sb.Append("坐标: N/A\n"); }
            float dist = (float)Vector3D.Distance(e.GetPosition(), MyAPIGateway.Session.Camera.Position);
            sb.AppendFormat("距离: {0:F1}m\n", dist);
            if (e.Parent != null) sb.AppendFormat("父实体: {0}\n", GetTypeCN(e.Parent));
            sb.AppendFormat("场景:{0} 可见:{1} 已关闭:{2}", e.InScene ? "是" : "否", e.Visible ? "是" : "否", e.Closed ? "是" : "否");
            if (e.HasInventory) sb.AppendFormat(" 库存:{0}槽", e.InventoryCount);
            if (e.Physics != null)
                sb.AppendFormat("\n质量:{0:F1}kg 速度:{1:F1}m/s", e.Physics.Mass, e.Physics.Speed);

            // --- 网格详情：方块数与完好率、武装状态 ---
            var grid = e as MyCubeGrid;
            if (grid != null)
            {
                int total = 0, intact = 0;
                try
                {
                    var blocks = grid.GetBlocks();
                    total = blocks.Count;
                    foreach (var b in blocks)
                        if (b.Integrity >= b.BuildIntegrity * 0.9f) intact++;
                }
                catch { }
                bool armed = _armedGridIds.Contains(e.EntityId);
                sb.AppendFormat("\n-- 网格 --\n静态:{0} 尺寸:{1}", grid.IsStatic ? "是" : "否", grid.GridSizeEnum);
                sb.AppendFormat("\n方块:{0} 完好:{1}({2:P0})", total, intact, total > 0 ? (double)intact / total : 0);
                sb.AppendFormat("\n武装: {0}", armed ? "是⚠" : "否");
                if (armed) sb.Append(" [此网格装有武器]");
            }

            // --- 角色详情：生死/玩家/机器人状态，氧气/能量/质量/移动 ---
            var chara = e as IMyCharacter;
            if (chara != null)
            {
                sb.AppendFormat("\n-- 角色 --\n死亡:{0} 玩家:{1} 机器人:{2}",
                    chara.IsDead ? "是" : "否", chara.IsPlayer ? "是" : "否", chara.IsBot ? "是" : "否");
                sb.AppendFormat("\n氧气:{0:P1} 能量:{1:P1} 质量:{2:F1}kg 移动:{3}",
                    chara.OxygenLevel, chara.SuitEnergyLevel, chara.CurrentMass, chara.CurrentMovementState);
            }
            DrawText(sb.ToString(), x, y, Color.White, 0.55f);
        }

        // ========== ESP 视觉增强绘制 ==========

        // 绘制视觉增强（ESP）覆盖层：实体标签、十字标记、轨迹线
        private void DrawEspOverlay(IMyCamera cam)
        {
            if (_sw <= 0f || _sh <= 0f) return;

            foreach (var e in _display)
            {
                // 获取实体世界坐标
                Vector3D pos;
                try { pos = e.GetPosition(); }
                catch { continue; }

                // 投影到屏幕坐标
                Vector3D sp3 = cam.WorldToScreen(ref pos);
                if (Vector3D.Dot(cam.WorldMatrix.Forward, pos - cam.Position) <= 0) continue;
                float sx = (float)((sp3.X + 1.0) * 0.5 * _sw);
                float sy = (float)((1.0 - sp3.Y) * 0.5 * _sh);
                if (float.IsNaN(sx) || float.IsNaN(sy) || float.IsInfinity(sx) || float.IsInfinity(sy)) continue;
                if (sx < 0f || sx > _sw || sy < 0f || sy > _sh) continue;
                Vector2 sp = new Vector2(sx, sy);

                // 确定标签颜色（按实体类型和威胁等级）
                Color c = GetEspColor(e);

                // 构建标签文本：名称 + 距离 + 速度，敌对武装网格加标记
                string name = e.DisplayName ?? GetTypeCN(e);
                float dist = (float)Vector3D.Distance(pos, cam.Position);
                bool hostileArmed = e is MyCubeGrid && _armedGridIds.Contains(e.EntityId) && !IsFriendly(e);
                string label = hostileArmed ? "[武装]" : "";
                label += name + " " + dist.ToString("F0") + "m";
                if (e.Physics?.Enabled == true && e.Physics.Speed > 20f)
                    label += " " + e.Physics.Speed.ToString("F0") + "m/s";

                // 根据实体类型绘制对应标记（12px 大小）
                float sz = 6f;
                DrawEntityMarker(e, sp.X, sp.Y, sz, c);

                // 在十字右侧绘制增强标签
                MyRenderProxy.DebugDrawText2D(new Vector2(sp.X + sz + 2, sp.Y - 8),
                    label, c, 0.5f, MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP, false);

                // 绘制运动轨迹线（基于位置历史，显示曲线路径）
                if (_posHistory.TryGetValue(e.EntityId, out var hist) && hist.Count >= 2)
                {
                    try
                    {
                        for (int hi = 1; hi < hist.Count; hi++)
                        {
                            Vector3D pa = hist[hi - 1];
                            Vector3D pb = hist[hi];
                            Vector3D spa = cam.WorldToScreen(ref pa);
                            Vector3D spb = cam.WorldToScreen(ref pb);
                            // 跳过摄像机后方的点
                            bool behindA = Vector3D.Dot(cam.WorldMatrix.Forward, pa - cam.Position) <= 0;
                            bool behindB = Vector3D.Dot(cam.WorldMatrix.Forward, pb - cam.Position) <= 0;
                            if (behindA || behindB) continue;
                            float ax = (float)((spa.X + 1.0) * 0.5 * _sw);
                            float ay = (float)((1.0 - spa.Y) * 0.5 * _sh);
                            float bx = (float)((spb.X + 1.0) * 0.5 * _sw);
                            float by = (float)((1.0 - spb.Y) * 0.5 * _sh);
                            if (float.IsNaN(ax) || float.IsNaN(ay) || float.IsNaN(bx) || float.IsNaN(by)) continue;
                            // 跳过超出屏幕范围的点（带 50px 容差，防止反折）
                            float margin = 50f;
                            if (ax < -margin || ax > _sw + margin || ay < -margin || ay > _sh + margin ||
                                bx < -margin || bx > _sw + margin || by < -margin || by > _sh + margin) continue;
                            // 透明度渐变：越新的点越亮（alpha 0.3 → 1.0）
                            float alpha = 0.3f + 0.7f * (float)hi / hist.Count;
                            Color segC = new Color(c.ToVector4() * alpha);
                            Vector2 pA = new Vector2(ax, ay);
                            Vector2 pB = new Vector2(bx, by);
                            // 基线
                            MyRenderProxy.DebugDrawLine2D(pA, pB, segC, segC, (Matrix?)null, false);
                            // 加粗：上下各偏移 1px 重绘，形成 3px 粗的描边效果
                            MyRenderProxy.DebugDrawLine2D(new Vector2(ax, ay - 1f), new Vector2(bx, by - 1f), segC, segC, (Matrix?)null, false);
                            MyRenderProxy.DebugDrawLine2D(new Vector2(ax, ay + 1f), new Vector2(bx, by + 1f), segC, segC, (Matrix?)null, false);
                        }
                    }
                    catch { }
                }
            }
        }

        // ========== WeaponCore 弹道绘制 ==========

        // 绘制 WeaponCore 弹道标记、速度线和预测轨迹
        private void DrawWcProjectiles(IMyCamera cam)
        {
            if (!_wcProjEnabled) return;
            if (!_wcApiReady || _wcProjectiles.Count == 0) return;

            foreach (var kv in _wcProjectiles)
            {
                var proj = kv.Value;
                Vector3D pos = proj.Position;

                // 投影到屏幕
                Vector3D sp3 = cam.WorldToScreen(ref pos);
                if (Vector3D.Dot(cam.WorldMatrix.Forward, pos - cam.Position) <= 0) continue;
                float sx = (float)((sp3.X + 1.0) * 0.5 * _sw);
                float sy = (float)((1.0 - sp3.Y) * 0.5 * _sh);
                if (float.IsNaN(sx) || float.IsNaN(sy) || float.IsInfinity(sx) || float.IsInfinity(sy)) continue;

                // 弹道颜色：根据阵营判断敌我
                Color projColor = IsWcFactionFriendly(proj.FactionId) ? Color.Cyan : Color.Yellow;
                Vector2 sp = new Vector2(sx, sy);

                // 1) 绘制弹道当前位置（箭头标记）
                float sz = 5f;
                DrawMarkerArrow(sp.X, sp.Y, sz, projColor);

                // 2) 绘制速度方向线（短线段）
                if (proj.Velocity.LengthSquared() > 1)
                {
                    Vector3D velEnd = pos + Vector3D.Normalize(proj.Velocity) * Math.Min(proj.Velocity.Length() * 0.5, 50.0);
                    Vector3D sp3End = cam.WorldToScreen(ref velEnd);
                    if (Vector3D.Dot(cam.WorldMatrix.Forward, velEnd - cam.Position) > 0)
                    {
                        float ex = (float)((sp3End.X + 1.0) * 0.5 * _sw);
                        float ey = (float)((1.0 - sp3End.Y) * 0.5 * _sh);
                        if (!float.IsNaN(ex) && !float.IsNaN(ey) && !float.IsInfinity(ex) && !float.IsInfinity(ey))
                        {
                            Color velColor = new Color(projColor, 0.5f);
                            MyRenderProxy.DebugDrawLine2D(sp, new Vector2(ex, ey), velColor, velColor, (Matrix?)null, false);
                        }
                    }
                }

                // 3) 绘制位置历史轨迹（渐变线）
                if (_wcProjHistory.TryGetValue((long)kv.Key, out var hist) && hist.Count >= 2)
                {
                    for (int i = 1; i < hist.Count; i++)
                    {
                        Vector3D pa = hist[i - 1];
                        Vector3D pb = hist[i];
                        Vector3D spa = cam.WorldToScreen(ref pa);
                        Vector3D spb = cam.WorldToScreen(ref pb);
                        bool behindA = Vector3D.Dot(cam.WorldMatrix.Forward, pa - cam.Position) <= 0;
                        bool behindB = Vector3D.Dot(cam.WorldMatrix.Forward, pb - cam.Position) <= 0;
                        if (behindA || behindB) continue;
                        float ax = (float)((spa.X + 1.0) * 0.5 * _sw);
                        float ay = (float)((1.0 - spa.Y) * 0.5 * _sh);
                        float bx = (float)((spb.X + 1.0) * 0.5 * _sw);
                        float by = (float)((1.0 - spb.Y) * 0.5 * _sh);
                        if (float.IsNaN(ax) || float.IsNaN(ay) || float.IsNaN(bx) || float.IsInfinity(by)) continue;
                        float margin = 50f;
                        if (ax < -margin || ax > _sw + margin || ay < -margin || ay > _sh + margin ||
                            bx < -margin || bx > _sw + margin || by < -margin || by > _sh + margin) continue;
                        float alpha = 0.2f + 0.8f * (float)i / hist.Count;
                        Color segC = new Color(projColor.ToVector4() * alpha);
                        MyRenderProxy.DebugDrawLine2D(new Vector2(ax, ay), new Vector2(bx, by), segC, segC, (Matrix?)null, false);
                    }
                }

                // 4) 绘制弹药类型标签
                if (!string.IsNullOrEmpty(proj.AmmoName))
                {
                    string label = proj.AmmoName;
                    if (proj.Age > 0) label += " [" + proj.Age + "]";
                    MyRenderProxy.DebugDrawText2D(new Vector2(sp.X + sz + 3, sp.Y - 6),
                        label, projColor, 0.45f, MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP, false);
                }
            }
        }

        // 判断 WeaponCore 阵营是否与玩家友好
        private static bool IsWcFactionFriendly(long factionId)
        {
            if (factionId == 0) return true;
            var player = MyAPIGateway.Session?.Player;
            if (player == null) return true;
            try
            {
                var relation = GetFactionRelationByFaction(factionId);
                return relation == MyRelationsBetweenFactions.Friends || relation == MyRelationsBetweenFactions.Allies;
            }
            catch { }
            return false;
        }

        // ========== 辅助方法 ==========

        // 通过反射获取实体的 OwnerId（缓存 PropertyInfo/FieldInfo 避免重复反射）
        private static long GetOwnerId(IMyEntity e)
        {
            try
            {
                // 网格：使用 BigOwners 列表（第一个大所有者）
                if (e is MyCubeGrid grid)
                {
                    try
                    {
                        var bigOwners = grid.BigOwners;
                        if (bigOwners != null && bigOwners.Count > 0)
                            return bigOwners[0];
                    }
                    catch { }
                }

                // 角色：如果是本地玩家，直接返回玩家 IdentityId
                if (e is IMyCharacter charEnt)
                {
                    var player = MyAPIGateway.Session?.Player;
                    if (player != null)
                    {
                        // 检查是否是玩家自己的角色
                        if (player.Character != null && charEnt.EntityId == player.Character.EntityId)
                            return player.IdentityId;
                    }
                    // 否则尝试 IdentityId 属性
                    try
                    {
                        var t = charEnt.GetType();
                        var prop = t.GetProperty("IdentityId", BindingFlags.Public | BindingFlags.Instance);
                        if (prop != null) return (long)prop.GetValue(charEnt, null);
                    }
                    catch { }
                }

                // 其他实体：尝试 Owner 属性/字段
                var et = e.GetType();
                if (!_ownerPropCache.TryGetValue(et, out var prop2))
                {
                    prop2 = et.GetProperty("Owner");
                    _ownerPropCache[et] = prop2;
                }
                if (prop2 != null) return (long)prop2.GetValue(e, null);

                if (!_ownerFieldCache.TryGetValue(et, out var field))
                {
                    field = et.GetField("Owner");
                    _ownerFieldCache[et] = field;
                }
                if (field != null) return (long)field.GetValue(e);
            }
            catch { }
            return 0;
        }

        // 获取两个阵营 ID 之间的关系
        private static MyRelationsBetweenFactions GetFactionRelationByFaction(long targetFactionId)
        {
            var player = MyAPIGateway.Session?.Player;
            if (player == null) return MyRelationsBetweenFactions.Neutral;

            var playerFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(player.IdentityId);
            if (playerFaction == null) return MyRelationsBetweenFactions.Neutral;
            if (playerFaction.FactionId == targetFactionId) return MyRelationsBetweenFactions.Friends;

            try
            {
                return MyAPIGateway.Session.Factions.GetRelationBetweenFactions(playerFaction.FactionId, targetFactionId);
            }
            catch { }
            return MyRelationsBetweenFactions.Neutral;
        }

        // 获取实体所属阵营 ID
        private static long GetEntityFactionId(IMyEntity e)
        {
            try
            {
                var factions = MyAPIGateway.Session?.Factions;
                if (factions == null) return 0;

                // 通过 OwnerId 查阵营
                long ownerId = GetOwnerId(e);
                if (ownerId != 0)
                {
                    var faction = factions.TryGetPlayerFaction(ownerId);
                    if (faction != null) return faction.FactionId;
                }
            }
            catch { }
            return 0;
        }

        // 获取实体与玩家的阵营关系
        private static MyRelationsBetweenFactions GetEntityRelation(IMyEntity e)
        {
            long factionId = GetEntityFactionId(e);
            if (factionId == 0) return MyRelationsBetweenFactions.Neutral;
            return GetFactionRelationByFaction(factionId);
        }

        // 判断实体是否与玩家友好（基于阵营关系）
        private static bool IsFriendly(IMyEntity e)
        {
            var relation = GetEntityRelation(e);
            return relation == MyRelationsBetweenFactions.Friends || relation == MyRelationsBetweenFactions.Allies;
        }

        // 判断实体是否与玩家敌对
        private static bool IsHostile(IMyEntity e)
        {
            return GetEntityRelation(e) == MyRelationsBetweenFactions.Enemies;
        }

        // 根据阵营关系获取颜色
        private static Color GetRelationColor(MyRelationsBetweenFactions relation)
        {
            switch (relation)
            {
                case MyRelationsBetweenFactions.Friends: return Color.LimeGreen;
                case MyRelationsBetweenFactions.Allies: return Color.SpringGreen;
                case MyRelationsBetweenFactions.Enemies: return Color.Red;
                case MyRelationsBetweenFactions.Neutral: return Color.Yellow;
                default: return Color.Gray;
            }
        }

        // 根据实体类型和状态获取 ESP 标记颜色（含武装威胁标记）
        private Color GetEspColor(IMyEntity e)
        {
            string tn = e.GetType().Name;

            // 行星：橙色（不受阵营影响）
            if (e is MyPlanet || tn.Contains("Planet")) return Color.Orange;
            // 小行星/体素：棕色（不受阵营影响）
            if (e is MyVoxelBase) return Color.SaddleBrown;
            // 浮游物：金色（不受阵营影响）
            if (e is MyFloatingObject) return Color.Gold;

            // 获取阵营关系
            var relation = GetEntityRelation(e);

            // 所有实体统一按阵营关系着色
            return GetRelationColor(relation);
        }

        // 根据实体类型获取中文名称
        private static string GetTypeCN(IMyEntity e)
        {
            string n = e.GetType().Name;
            if (n.StartsWith("My")) n = n.Substring(2);
            if (n == "CubeGrid") return "网格";
            if (n == "Character") return "角色";
            if (n.Contains("Planet")) return "行星";
            if (n.Contains("Voxel")) return "体素";
            if (n == "FloatingObject") return "浮游物";
            if (n == "InventoryBagEntity") return "背包";
            if (n == "Meteor") return "流星";
            return n;
        }

        // 绘制文本（DebugDrawText2D 的简化封装）
        private static void DrawText(string text, float x, float y, Color color, float scale)
        {
            MyRenderProxy.DebugDrawText2D(new Vector2(x, y), text, color, scale,
                MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP, false);
        }

        // 绘制矩形边框（用 4 条 DebugDrawLine2D 模拟，无填充）
        private static void FillRect(float x, float y, float w, float h, Color color)
        {
            // 上边
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y), new Vector2(x + w, y), color, color, (Matrix?)null, false);
            // 下边
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y + h), new Vector2(x + w, y + h), color, color, (Matrix?)null, false);
            // 左边
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y), new Vector2(x, y + h), color, color, (Matrix?)null, false);
            // 右边
            MyRenderProxy.DebugDrawLine2D(new Vector2(x + w, y), new Vector2(x + w, y + h), color, color, (Matrix?)null, false);
        }

        // ========== 实体类型标记绘制方法 ==========

        // 菱形标记 ◇（网格）
        private static void DrawMarkerDiamond(float x, float y, float sz, Color c)
        {
            MyRenderProxy.DebugDrawLine2D(new Vector2(x - sz, y), new Vector2(x, y - sz), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y - sz), new Vector2(x + sz, y), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x + sz, y), new Vector2(x, y + sz), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y + sz), new Vector2(x - sz, y), c, c, (Matrix?)null, false);
        }

        // 圆形标记 ○（角色）
        private static void DrawMarkerCircle(float x, float y, float sz, Color c)
        {
            int segments = 12;
            float step = 2f * (float)Math.PI / segments;
            for (int i = 0; i < segments; i++)
            {
                float a1 = step * i;
                float a2 = step * (i + 1);
                float x1 = x + (float)Math.Cos(a1) * sz;
                float y1 = y + (float)Math.Sin(a1) * sz;
                float x2 = x + (float)Math.Cos(a2) * sz;
                float y2 = y + (float)Math.Sin(a2) * sz;
                MyRenderProxy.DebugDrawLine2D(new Vector2(x1, y1), new Vector2(x2, y2), c, c, (Matrix?)null, false);
            }
        }

        // 同心圆标记 ◎（行星）
        private static void DrawMarkerPlanet(float x, float y, float sz, Color c)
        {
            DrawMarkerCircle(x, y, sz, c);
            DrawMarkerCircle(x, y, sz * 0.5f, c);
        }

        // 三角形标记 △（小行星）
        private static void DrawMarkerTriangle(float x, float y, float sz, Color c)
        {
            float h = sz * (float)Math.Sqrt(3) / 2f;
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y - sz), new Vector2(x + h, y + sz / 2f), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x + h, y + sz / 2f), new Vector2(x - h, y + sz / 2f), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x - h, y + sz / 2f), new Vector2(x, y - sz), c, c, (Matrix?)null, false);
        }

        // 星形标记 ✦（浮游物）
        private static void DrawMarkerStar(float x, float y, float sz, Color c)
        {
            int points = 4;
            float outerR = sz;
            float innerR = sz * 0.4f;
            float step = (float)Math.PI / points;
            for (int i = 0; i < points * 2; i++)
            {
                float r = (i % 2 == 0) ? outerR : innerR;
                float a = step * i - (float)Math.PI / 2f;
                float nx = x + (float)Math.Cos(a) * r;
                float ny = y + (float)Math.Sin(a) * r;
                float na = step * (i + 1) - (float)Math.PI / 2f;
                float nr = ((i + 1) % 2 == 0) ? outerR : innerR;
                float nnx = x + (float)Math.Cos(na) * nr;
                float nny = y + (float)Math.Sin(na) * nr;
                MyRenderProxy.DebugDrawLine2D(new Vector2(nx, ny), new Vector2(nnx, nny), c, c, (Matrix?)null, false);
            }
        }

        // 箭头标记 →（弹道）
        private static void DrawMarkerArrow(float x, float y, float sz, Color c)
        {
            // 箭头主体
            MyRenderProxy.DebugDrawLine2D(new Vector2(x - sz, y), new Vector2(x + sz, y), c, c, (Matrix?)null, false);
            // 箭头头部
            MyRenderProxy.DebugDrawLine2D(new Vector2(x + sz, y), new Vector2(x + sz * 0.5f, y - sz * 0.5f), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x + sz, y), new Vector2(x + sz * 0.5f, y + sz * 0.5f), c, c, (Matrix?)null, false);
        }

        // 十字标记 +（通用/未知）
        private static void DrawMarkerCross(float x, float y, float sz, Color c)
        {
            MyRenderProxy.DebugDrawLine2D(new Vector2(x - sz, y), new Vector2(x + sz, y), c, c, (Matrix?)null, false);
            MyRenderProxy.DebugDrawLine2D(new Vector2(x, y - sz), new Vector2(x, y + sz), c, c, (Matrix?)null, false);
        }

        // 根据实体类型获取对应标记绘制方法
        private static void DrawEntityMarker(IMyEntity e, float x, float y, float sz, Color c)
        {
            string tn = e.GetType().Name;

            if (e is MyCubeGrid)
            {
                DrawMarkerDiamond(x, y, sz, c);
            }
            else if (e is IMyCharacter)
            {
                DrawMarkerCircle(x, y, sz, c);
            }
            else if (e is MyPlanet || tn.Contains("Planet"))
            {
                DrawMarkerPlanet(x, y, sz, c);
            }
            else if (e is MyVoxelBase)
            {
                DrawMarkerTriangle(x, y, sz, c);
            }
            else if (e is MyFloatingObject)
            {
                DrawMarkerStar(x, y, sz, c);
            }
            else
            {
                DrawMarkerCross(x, y, sz, c);
            }
        }
    }
}
