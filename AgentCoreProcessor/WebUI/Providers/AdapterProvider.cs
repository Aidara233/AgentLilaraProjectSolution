using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AgentCoreProcessor.Adapter;
using AgentCoreProcessor.Engine;
using AgentLilara.PluginSDK.WebUI;
using ActionResult = AgentLilara.PluginSDK.WebUI.ActionResult;

namespace AgentCoreProcessor.WebUI.Providers;

[WebUIProvider(BuiltIn = true)]
internal class AdapterProvider : IWebUIProvider
{
    private readonly MasterEngine _engine;
    private AdapterManager Adapters => _engine.Adapters;

    public string Id => "adapter-provider";
    public string DisplayName => "适配器";

    public AdapterProvider(MasterEngine engine)
    {
        _engine = engine;
        Pages = BuildPages();
    }

    public IReadOnlyList<PageDefinition> Pages { get; }

    private static string SrcId(string platform, string suffix) => $"adapter-{platform}-{suffix}";

    private List<PageDefinition> BuildPages()
    {
        var pages = new List<PageDefinition>();

        // ═══ 总览 ═══
        pages.Add(new()
        {
            Route = "adapters",
            Meta = new PageMeta { Title = "适配器总览", Icon = "bi-plug", Group = "适配器", Order = 100 },
            Cards = new List<CardDefinition>
            {
                new()
                {
                    Id = "adapter-stats", Type = CardType.Status, DataSourceId = "adapter-stats", Title = "适配器统计",
                    Schema = new StatusSchema
                    {
                        Fields = new()
                        {
                            new() { Field = "registered", Label = "已注册" },
                            new() { Field = "enabled", Label = "已启用" },
                            new() { Field = "connected", Label = "已连接" },
                            new() { Field = "traffic", Label = "总收发" }
                        }
                    },
                    Layout = new() { PreferredCols = 6 }
                },
                new()
                {
                    Id = "adapter-list", Type = CardType.Table, DataSourceId = "adapter-list", Title = "适配器列表",
                    Schema = new TableSchema
                    {
                        Columns = new()
                        {
                            new() { Field = "id", Header = "ID", Width = "120px" },
                            new() { Field = "platform", Header = "平台", Width = "80px", Format = ColumnFormat.Badge },
                            new() { Field = "state", Header = "状态", Width = "90px" },
                            new() { Field = "rx", Header = "RX", Width = "70px" },
                            new() { Field = "tx", Header = "TX", Width = "70px" }
                        },
                        RowActions = new()
                        {
                            new() { Id = "toggle", Label = "启用/禁用" },
                            new() { Id = "delete", Label = "删除", Danger = true, Confirm = "确认删除此适配器？该操作会停止并删除配置文件。" }
                        },
                        RowKeyField = "id",
                        Paginated = false
                    },
                    Layout = new() { PreferredCols = 6 },
                    AffectedDataSourceIds = new[] { "adapter-stats" }
                },
                new()
                {
                    Id = "adapter-create", Type = CardType.Form, DataSourceId = "adapter-create", Title = "新建适配器",
                    Schema = new FormSchema
                    {
                        Fields = new()
                        {
                            new() { Field = "type", Label = "类型", Type = FormFieldType.Select, Required = true,
                                Options = new() { new() { Value = "onebot", Label = "OneBot" }, new() { Value = "file", Label = "File" }, new() { Value = "http", Label = "HTTP/WS" }, new() { Value = "icalingua", Label = "Icalingua" }, new() { Value = "qqofficial", Label = "官方QQ机器人" } } },
                            new() { Field = "id", Label = "ID", Type = FormFieldType.Text, Placeholder = "唯一标识", Required = true }
                        }
                    },
                    Layout = new() { PreferredCols = 6 },
                    AffectedDataSourceIds = new[] { "adapter-list", "adapter-stats" }
                }
            },
            DataSources = new List<DataSourceDefinition>
            {
                new() { Id = "adapter-stats",  Factory = () => new AdapterStatsSource(Adapters) },
                new() { Id = "adapter-list",   Factory = () => new AdapterListSource(Adapters) },
                new() { Id = "adapter-create", Factory = () => new AdapterCreateSource(Adapters) }
            }
        });

        // ═══ OneBot 详情 ═══
        pages.Add(BuildPlatformPage("onebot", "OneBot 适配器", new()
        {
            // 实例选择器
            new()
            {
                Id = "onebot-picker",
                Type = CardType.Table,
                DataSourceId = SrcId("onebot", "picker"),
                Title = "实例",
                Schema = new TableSchema
                {
                    Columns = new()
                    {
                        new() { Field = "id", Header = "ID", Width = "100px" },
                        new() { Field = "state", Header = "状态", Width = "90px" },
                        new() { Field = "rx", Header = "RX", Width = "60px" },
                        new() { Field = "tx", Header = "TX", Width = "60px" }
                    },
                    RowKeyField = "id",
                    Paginated = false
                },
                LinkEvent = "adapter-selected",
                Layout = new() { Order = 0, PreferredCols = 12 }
            },
            // 运行状态
            new()
            {
                Id = "onebot-status",
                Type = CardType.Status,
                DataSourceId = SrcId("onebot", "status"),
                Title = "运行状态",
                Schema = new StatusSchema
                {
                    Fields = new()
                    {
                        new() { Field = "platform", Label = "平台" },
                        new() { Field = "state", Label = "状态", Type = StatusFieldType.Indicator },
                        new() { Field = "rx", Label = "接收" },
                        new() { Field = "tx", Label = "发送" },
                        new() { Field = "started", Label = "启动时间" },
                        new() { Field = "reconnect", Label = "重连次数" },
                        new() { Field = "last_error", Label = "最后错误", IsMultiline = true }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 1, PreferredCols = 4 }
            },
            // 控制面板
            new()
            {
                Id = "onebot-control",
                Type = CardType.Status,
                DataSourceId = SrcId("onebot", "control"),
                Title = "控制",
                Schema = new StatusSchema
                {
                    Fields = new()
                    {
                        new() { Field = "auto_start", Label = "自动启动" },
                        new() { Field = "debug", Label = "调试模式" }
                    },
                    Actions = new()
                    {
                        new() { Id = "enable", Label = "启用" },
                        new() { Id = "disable", Label = "禁用" },
                        new() { Id = "toggle_auto", Label = "切换自动启动" },
                        new() { Id = "toggle_debug", Label = "切换调试模式" }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 2, PreferredCols = 4 },
                // 启停会改变同页状态卡与实例列表。
                AffectedDataSourceIds = new[] { SrcId("onebot", "status"), SrcId("onebot", "picker") }
            },
            // 连接配置
            new()
            {
                Id = "onebot-config",
                Type = CardType.Form,
                DataSourceId = SrcId("onebot", "config"),
                Title = "连接配置",
                Schema = new FormSchema
                {
                    Fields = new()
                    {
                        new() { Field = "ws_url", Label = "WS URL", Type = FormFieldType.Text, Required = true },
                        new() { Field = "http_url", Label = "HTTP URL", Type = FormFieldType.Text },
                        new() { Field = "token", Label = "Token", Type = FormFieldType.Password },
                        new() { Field = "http_token", Label = "HTTP Token", Type = FormFieldType.Password },
                        new() { Field = "filter_mode", Label = "过滤模式", Type = FormFieldType.Select,
                            Options = new() { new() { Value = "none", Label = "无" }, new() { Value = "whitelist", Label = "白名单" }, new() { Value = "blacklist", Label = "黑名单" } } },
                        new() { Field = "bot_names", Label = "机器人名（逗号分隔）", Type = FormFieldType.Text },
                        new() { Field = "filter_list", Label = "过滤列表（换行分隔）", Type = FormFieldType.TextArea }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 3, PreferredCols = 4 }
            }
        }));

        // ═══ File 详情 ═══
        pages.Add(BuildPlatformPage("file", "File 适配器", new()
        {
            new()
            {
                Id = "file-picker",
                Type = CardType.Table,
                DataSourceId = SrcId("file", "picker"),
                Title = "实例",
                Schema = new TableSchema
                {
                    Columns = new()
                    {
                        new() { Field = "id", Header = "ID", Width = "100px" },
                        new() { Field = "state", Header = "状态", Width = "90px" },
                        new() { Field = "rx", Header = "RX", Width = "60px" },
                        new() { Field = "tx", Header = "TX", Width = "60px" }
                    },
                    RowKeyField = "id",
                    Paginated = false
                },
                LinkEvent = "adapter-selected",
                Layout = new() { Order = 0, PreferredCols = 12 }
            },
            new()
            {
                Id = "file-status",
                Type = CardType.Status,
                DataSourceId = SrcId("file", "status"),
                Title = "运行状态",
                Schema = new StatusSchema
                {
                    Fields = new()
                    {
                        new() { Field = "platform", Label = "平台" },
                        new() { Field = "state", Label = "状态", Type = StatusFieldType.Indicator },
                        new() { Field = "rx", Label = "接收" },
                        new() { Field = "tx", Label = "发送" },
                        new() { Field = "started", Label = "启动时间" }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 1, PreferredCols = 4 }
            },
            new()
            {
                Id = "file-config",
                Type = CardType.Form,
                DataSourceId = SrcId("file", "config"),
                Title = "目录配置",
                Schema = new FormSchema
                {
                    Fields = new()
                    {
                        new() { Field = "input_dir", Label = "输入目录", Type = FormFieldType.Text },
                        new() { Field = "output_dir", Label = "输出目录", Type = FormFieldType.Text },
                        new() { Field = "poll_ms", Label = "轮询间隔 (ms)", Type = FormFieldType.Number }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 2, PreferredCols = 4 }
            }
        }));

        // ═══ HTTP/WS 桥接详情 ═══
        pages.Add(BuildPlatformPage("http", "HTTP/WS 桥接适配器", new()
        {
            new()
            {
                Id = "http-picker",
                Type = CardType.Table,
                DataSourceId = SrcId("http", "picker"),
                Title = "实例",
                Schema = new TableSchema
                {
                    Columns = new()
                    {
                        new() { Field = "id", Header = "ID", Width = "100px" },
                        new() { Field = "state", Header = "状态", Width = "90px" },
                        new() { Field = "rx", Header = "RX", Width = "60px" },
                        new() { Field = "tx", Header = "TX", Width = "60px" }
                    },
                    RowKeyField = "id",
                    Paginated = false
                },
                LinkEvent = "adapter-selected",
                Layout = new() { Order = 0, PreferredCols = 12 }
            },
            new()
            {
                Id = "http-status",
                Type = CardType.Status,
                DataSourceId = SrcId("http", "status"),
                Title = "运行状态",
                Schema = new StatusSchema
                {
                    Fields = new()
                    {
                        new() { Field = "platform", Label = "平台" },
                        new() { Field = "state", Label = "状态", Type = StatusFieldType.Indicator },
                        new() { Field = "rx", Label = "接收" },
                        new() { Field = "tx", Label = "发送" },
                        new() { Field = "started", Label = "启动时间" }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 1, PreferredCols = 4 }
            },
            new()
            {
                Id = "http-config",
                Type = CardType.Form,
                DataSourceId = SrcId("http", "config"),
                Title = "桥接配置",
                Schema = new FormSchema
                {
                    Fields = new()
                    {
                        new() { Field = "port", Label = "端口", Type = FormFieldType.Number },
                        new() { Field = "token", Label = "访问令牌", Type = FormFieldType.Password },
                        new() { Field = "default_channel", Label = "默认频道", Type = FormFieldType.Text },
                        new() { Field = "channel_prefix", Label = "频道前缀", Type = FormFieldType.Text },
                        new() { Field = "burst_timeout_ms", Label = "阻塞超时 (ms)", Type = FormFieldType.Number },
                        new() { Field = "settle_checks", Label = "稳定判定次数", Type = FormFieldType.Number }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 2, PreferredCols = 4 }
            }
        }));

        // ═══ Icalingua 详情 ═══
        pages.Add(BuildPlatformPage("icalingua", "Icalingua 适配器", new()
        {
            // 实例选择器
            new()
            {
                Id = "icalingua-picker",
                Type = CardType.Table,
                DataSourceId = SrcId("icalingua", "picker"),
                Title = "实例",
                Schema = new TableSchema
                {
                    Columns = new()
                    {
                        new() { Field = "id", Header = "ID", Width = "100px" },
                        new() { Field = "state", Header = "状态", Width = "90px" },
                        new() { Field = "rx", Header = "RX", Width = "60px" },
                        new() { Field = "tx", Header = "TX", Width = "60px" }
                    },
                    RowKeyField = "id",
                    Paginated = false
                },
                LinkEvent = "adapter-selected",
                Layout = new() { Order = 0, PreferredCols = 12 }
            },
            // 运行状态
            new()
            {
                Id = "icalingua-status",
                Type = CardType.Status,
                DataSourceId = SrcId("icalingua", "status"),
                Title = "运行状态",
                Schema = new StatusSchema
                {
                    Fields = new()
                    {
                        new() { Field = "platform", Label = "平台" },
                        new() { Field = "state", Label = "状态", Type = StatusFieldType.Indicator },
                        new() { Field = "rx", Label = "接收" },
                        new() { Field = "tx", Label = "发送" },
                        new() { Field = "started", Label = "启动时间" },
                        new() { Field = "reconnect", Label = "重连次数" },
                        new() { Field = "last_error", Label = "最后错误", IsMultiline = true }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 1, PreferredCols = 4 }
            },
            // 连接配置
            new()
            {
                Id = "icalingua-config",
                Type = CardType.Form,
                DataSourceId = SrcId("icalingua", "config"),
                Title = "连接配置",
                Schema = new FormSchema
                {
                    Fields = new()
                    {
                        new() { Field = "server", Label = "Bridge 地址", Type = FormFieldType.Text, Required = true,
                            Placeholder = "http://127.0.0.1:6789" },
                        new() { Field = "private_key", Label = "ed25519 私钥", Type = FormFieldType.Password,
                            Placeholder = "与 Bridge pubKey 配对的私钥 seed（base64/hex）" },
                        new() { Field = "filter_mode", Label = "过滤模式", Type = FormFieldType.Select,
                            Options = new() { new() { Value = "none", Label = "无" }, new() { Value = "whitelist", Label = "白名单" }, new() { Value = "blacklist", Label = "黑名单" } } },
                        new() { Field = "bot_names", Label = "机器人名（逗号分隔）", Type = FormFieldType.Text },
                        new() { Field = "filter_list", Label = "过滤列表（换行分隔）", Type = FormFieldType.TextArea }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 2, PreferredCols = 4 }
            }
        }));

        // ═══ 官方 QQ 机器人详情 ═══
        pages.Add(BuildPlatformPage("qqofficial", "官方 QQ 机器人适配器", new()
        {
            new()
            {
                Id = "qqofficial-picker",
                Type = CardType.Table,
                DataSourceId = SrcId("qqofficial", "picker"),
                Title = "实例",
                Schema = new TableSchema
                {
                    Columns = new()
                    {
                        new() { Field = "id", Header = "ID", Width = "100px" },
                        new() { Field = "state", Header = "状态", Width = "90px" },
                        new() { Field = "rx", Header = "RX", Width = "60px" },
                        new() { Field = "tx", Header = "TX", Width = "60px" }
                    },
                    RowKeyField = "id",
                    Paginated = false
                },
                LinkEvent = "adapter-selected",
                Layout = new() { Order = 0, PreferredCols = 12 }
            },
            new()
            {
                Id = "qqofficial-status",
                Type = CardType.Status,
                DataSourceId = SrcId("qqofficial", "status"),
                Title = "运行状态",
                Schema = new StatusSchema
                {
                    Fields = new()
                    {
                        new() { Field = "platform", Label = "平台" },
                        new() { Field = "state", Label = "状态", Type = StatusFieldType.Indicator },
                        new() { Field = "rx", Label = "接收" },
                        new() { Field = "tx", Label = "发送" },
                        new() { Field = "started", Label = "启动时间" },
                        new() { Field = "reconnect", Label = "重连次数" },
                        new() { Field = "last_error", Label = "最后错误", IsMultiline = true }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 1, PreferredCols = 4 }
            },
            new()
            {
                Id = "qqofficial-config",
                Type = CardType.Form,
                DataSourceId = SrcId("qqofficial", "config"),
                Title = "连接配置",
                Schema = new FormSchema
                {
                    Fields = new()
                    {
                        new() { Field = "app_id", Label = "AppID", Type = FormFieldType.Text, Required = true,
                            Placeholder = "开放平台机器人 AppID" },
                        new() { Field = "app_secret", Label = "AppSecret", Type = FormFieldType.Password, Required = true,
                            Placeholder = "开放平台机器人 AppSecret" },
                        new() { Field = "intents", Label = "Intents", Type = FormFieldType.Text,
                            Placeholder = "默认 33554432（1<<25：群@+单聊）" },
                        new() { Field = "enable_c2c", Label = "接收单聊", Type = FormFieldType.Toggle },
                        new() { Field = "enable_group", Label = "接收群聊@", Type = FormFieldType.Toggle },
                        new() { Field = "enable_guild", Label = "接收频道@", Type = FormFieldType.Toggle },
                        new() { Field = "map_openid", Label = "数字ID映射", Type = FormFieldType.Toggle },
                        new() { Field = "max_msg_seq", Label = "单条回复上限", Type = FormFieldType.Text,
                            Placeholder = "默认 5" }
                    }
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = 2, PreferredCols = 4 }
            }
        }));

        return pages;
    }

    private PageDefinition BuildPlatformPage(string platform, string title, List<CardDefinition> baseCards)
    {
        var cards = new List<CardDefinition>(baseCards);
        var dataSources = new List<DataSourceDefinition>
        {
            // 页面作用域：每个标签页独立保存选中的适配器实例。
            new() { Id = SrcId(platform, "picker"), Factory = () => new PlatformPickerSource(Adapters, platform) },
            new() { Id = SrcId(platform, "status"), Factory = () => new AdapterStatusSource(Adapters) },
            new() { Id = SrcId(platform, "control"), Factory = () => new AdapterControlSource(Adapters) },
            new() { Id = SrcId(platform, "config"), Factory = () => new AdapterConfigSource(Adapters) }
        };

        // 从适配器实例动态获取可用操作（而非硬编码列表）
        var actions = GetAdapterActions(platform);
        int actionOrder = baseCards.Count;
        foreach (var a in actions)
        {
            var dsId = SrcId(platform, $"action-{a.Name}");
            cards.Add(new()
            {
                Id = $"{platform}-action-{a.Name}",
                Type = CardType.Action,
                DataSourceId = dsId,
                Title = a.Label,
                Schema = new ActionCardSchema
                {
                    ActionId = a.Name,
                    ActionLabel = a.Label,
                    Description = a.Description,
                    Params = a.Params.Select(p => new ActionParamDef
                    {
                        Name = p.Name,
                        Label = p.Label,
                        Type = p.Type,
                        Required = p.Required
                    }).ToList(),
                    SubmitLabel = "执行"
                },
                ListenEvent = "adapter-selected",
                Layout = new() { Order = actionOrder++, PreferredCols = 4 }
            });
            dataSources.Add(new() { Id = dsId, Factory = () => new ActionExecSource(Adapters, a.Name) });
        }

        return new()
        {
            Route = $"adapters/{platform}",
            Meta = new PageMeta { Title = title, Icon = "bi-plug", Group = "适配器", Order = platform == "onebot" ? 101 : 102 },
            Cards = cards.AsReadOnly(),
            DataSources = dataSources.AsReadOnly()
        };
    }

    private List<AdapterAction> GetAdapterActions(string platform)
    {
        // 找到第一个匹配类型的适配器实例，查询其可用操作
        var adapterId = Adapters.GetAllConfigs()
            .FirstOrDefault(c => c.Type.Equals(platform, StringComparison.OrdinalIgnoreCase))?.Id;
        if (adapterId == null) return new();

        return Adapters.GetAdapterById(adapterId)?.GetAvailableActions() ?? new();
    }
}

// ════════════════════════════════════════════════════════
// 数据源
// ════════════════════════════════════════════════════════

internal class AdapterStatsSource : IDataSource
{
    private readonly AdapterManager _adapters;
    public bool SupportsPush => true;
    public AdapterStatsSource(AdapterManager adapters) { _adapters = adapters; }

    public IDisposable? Subscribe(Action<JsonNode?> callback)
    {
        void OnChanged() => callback(null);
        _adapters.OnAdaptersChanged += OnChanged;
        return new ActionDisposable(() => _adapters.OnAdaptersChanged -= OnChanged);
    }

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        var all = _adapters.GetAllStatuses();
        var connected = all.Count(s => s.State == AdapterConnectionState.Connected);
        var totalRx = all.Sum(s => (long)s.MessagesReceived);
        var totalTx = all.Sum(s => (long)s.MessagesSent);
        return Task.FromResult(new DataResult
        {
            Data = new JsonObject
            {
                ["registered"] = all.Count,
                ["enabled"] = all.Count(s => s.Enabled),
                ["connected"] = connected,
                ["traffic"] = $"RX {totalRx:N0} / TX {totalTx:N0}"
            }
        });
    }

    public Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
        => Task.FromResult(new ActionResult { Success = false, Message = "不支持操作" });
}

internal class AdapterListSource : IDataSource
{
    private readonly AdapterManager _adapters;
    public bool SupportsPush => true;

    public AdapterListSource(AdapterManager adapters) { _adapters = adapters; }

    public IDisposable? Subscribe(Action<JsonNode?> callback)
    {
        void OnChanged() => callback(null);
        _adapters.OnAdaptersChanged += OnChanged;
        return new ActionDisposable(() => _adapters.OnAdaptersChanged -= OnChanged);
    }

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        var configs = _adapters.GetAllConfigs().ToDictionary(c => c.Id, c => c.Type);
        var arr = new JsonArray();
        foreach (var s in _adapters.GetAllStatuses())
        {
            var type = configs.GetValueOrDefault(s.Id, s.Platform.ToLowerInvariant());
            arr.Add(new JsonObject
            {
                ["id"] = s.Id,
                ["platform"] = type,
                ["state"] = s.State.ToString(),
                ["rx"] = s.MessagesReceived,
                ["tx"] = s.MessagesSent,
                ["_link"] = $"/p/adapters/{type}"
            });
        }
        return Task.FromResult(new DataResult { Data = arr, TotalCount = arr.Count });
    }

    public async Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
    {
        if (data == null) return new ActionResult { Success = false, Message = "缺少行数据" };
        var id = data["id"]?.ToString();
        if (string.IsNullOrEmpty(id)) return new ActionResult { Success = false, Message = "未指定适配器" };

        switch (action)
        {
            case "toggle":
                var ok = _adapters.IsEnabled(id)
                    ? await _adapters.DisableAsync(id)
                    : await _adapters.EnableAsync(id);
                return new ActionResult
                {
                    Success = ok,
                    Message = ok ? (_adapters.IsEnabled(id) ? "已启用" : "已禁用") : "操作失败"
                };
            case "delete":
                var removed = await _adapters.RemoveAsync(id);
                return new ActionResult { Success = removed, Message = removed ? "已删除" : "删除失败" };
            default:
                return new ActionResult { Success = false, Message = $"未知操作: {action}" };
        }
    }
}

internal class AdapterCreateSource : IDataSource
{
    private readonly AdapterManager _adapters;
    public bool SupportsPush => false;
    public AdapterCreateSource(AdapterManager adapters) { _adapters = adapters; }

    public IDisposable? Subscribe(Action<JsonNode?> callback) => null;

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
        => Task.FromResult(new DataResult { Data = new JsonObject() });

    public async Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
    {
        if (data == null) return new ActionResult { Success = false, Message = "缺少参数" };
        var type = data["type"]?.ToString();
        var id = data["id"]?.ToString();
        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(id))
            return new ActionResult { Success = false, Message = "类型和ID不能为空" };

        var config = new AdapterInstanceConfig { Id = id, Type = type, Enabled = true };
        var ok = await _adapters.AddAsync(config);
        return new ActionResult { Success = ok, Message = ok ? $"已创建 {id}" : $"创建失败，ID \"{id}\" 可能已存在" };
    }
}

internal class PlatformPickerSource : IDataSource
{
    private readonly AdapterManager _adapters;
    private readonly string _platform;
    public bool SupportsPush => true;

    public PlatformPickerSource(AdapterManager adapters, string platform)
    {
        _adapters = adapters;
        _platform = platform;
    }

    public IDisposable? Subscribe(Action<JsonNode?> callback)
    {
        void OnChanged() => callback(null);
        _adapters.OnAdaptersChanged += OnChanged;
        return new ActionDisposable(() => _adapters.OnAdaptersChanged -= OnChanged);
    }

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        // 按 config Type 过滤（不是 adapter Platform），Type=onebot 对应 Platform=qq
        var ids = new HashSet<string>(_adapters.GetAllConfigs()
            .Where(c => c.Type.Equals(_platform, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Id));
        var arr = new JsonArray();
        foreach (var s in _adapters.GetAllStatuses().Where(s => ids.Contains(s.Id)))
        {
            arr.Add(new JsonObject
            {
                ["id"] = s.Id,
                ["state"] = s.State.ToString(),
                ["rx"] = s.MessagesReceived,
                ["tx"] = s.MessagesSent
            });
        }
        return Task.FromResult(new DataResult { Data = arr, TotalCount = arr.Count });
    }

    public Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
        => Task.FromResult(new ActionResult { Success = false, Message = "不支持操作" });
}

internal class AdapterStatusSource : IDataSource
{
    private readonly AdapterManager _adapters;
    public bool SupportsPush => true;
    private string? _selectedId;

    public AdapterStatusSource(AdapterManager adapters) { _adapters = adapters; }

    public IDisposable? Subscribe(Action<JsonNode?> callback)
    {
        void OnChanged() { if (_selectedId != null) callback(null); }
        _adapters.OnAdaptersChanged += OnChanged;
        return new ActionDisposable(() => _adapters.OnAdaptersChanged -= OnChanged);
    }

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        var id = query?.Extra?["id"]?.ToString() ?? _selectedId;
        _selectedId = id;
        if (string.IsNullOrEmpty(id))
            return Task.FromResult(new DataResult { Data = new JsonObject { ["state"] = "未选择实例" } });

        var s = _adapters.GetAdapterById(id)?.GetStatus();
        if (s == null)
            return Task.FromResult(new DataResult { Data = new JsonObject { ["state"] = "实例不存在" } });

        return Task.FromResult(new DataResult
        {
            Data = new JsonObject
            {
                ["platform"] = s.Platform,
                ["state"] = s.State.ToString(),
                ["rx"] = s.MessagesReceived,
                ["tx"] = s.MessagesSent,
                ["started"] = s.StartedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-",
                ["reconnect"] = s.ReconnectCount,
                ["last_error"] = s.LastError ?? ""
            }
        });
    }

    public Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
        => Task.FromResult(new ActionResult { Success = false, Message = "不支持操作" });
}

internal class AdapterControlSource : IDataSource
{
    private readonly AdapterManager _adapters;
    public bool SupportsPush => true;
    private string? _selectedId;

    public AdapterControlSource(AdapterManager adapters) { _adapters = adapters; }

    public IDisposable? Subscribe(Action<JsonNode?> callback)
    {
        void OnChanged() { if (_selectedId != null) callback(null); }
        _adapters.OnAdaptersChanged += OnChanged;
        return new ActionDisposable(() => _adapters.OnAdaptersChanged -= OnChanged);
    }

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        var id = query?.Extra?["id"]?.ToString() ?? _selectedId;
        _selectedId = id;
        if (string.IsNullOrEmpty(id))
            return Task.FromResult(new DataResult { Data = new JsonObject { ["auto_start"] = "-" } });

        var cfg = _adapters.GetConfigById(id);
        var enabled = _adapters.IsEnabled(id);
        return Task.FromResult(new DataResult
        {
            Data = new JsonObject
            {
                ["auto_start"] = cfg?.AutoStart == true ? "是" : "否",
                ["debug"] = cfg?.AutoStartDebug == true ? "是" : "否",
                ["_disabled_actions"] = new JsonArray(enabled ? (JsonValue)"enable" : (JsonValue)"disable")
            }
        });
    }

    public async Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
    {
        var id = _selectedId;
        if (string.IsNullOrEmpty(id)) return new ActionResult { Success = false, Message = "未选择实例" };

        switch (action)
        {
            case "enable":
            {
                var enabled = await _adapters.EnableAsync(id);
                return new ActionResult { Success = enabled, Message = enabled ? "已启用" : "启用失败" };
            }
            case "disable":
            {
                var disabled = await _adapters.DisableAsync(id);
                return new ActionResult { Success = disabled, Message = disabled ? "已禁用" : "禁用失败" };
            }
            case "toggle_auto":
            {
                var cfg = _adapters.GetConfigById(id);
                if (cfg == null) return new ActionResult { Success = false, Message = "配置不存在" };
                cfg.AutoStart = !cfg.AutoStart;
                _adapters.UpdateConfig(cfg);
                return new ActionResult { Success = true, Message = cfg.AutoStart ? "自动启动已开启" : "自动启动已关闭" };
            }
            case "toggle_debug":
            {
                var cfg = _adapters.GetConfigById(id);
                if (cfg == null) return new ActionResult { Success = false, Message = "配置不存在" };
                cfg.AutoStartDebug = !cfg.AutoStartDebug;
                _adapters.UpdateConfig(cfg);
                return new ActionResult { Success = true, Message = cfg.AutoStartDebug ? "调试模式已开启" : "调试模式已关闭" };
            }
            default:
                return new ActionResult { Success = false, Message = $"未知操作: {action}" };
        }
    }
}

internal class AdapterConfigSource : IDataSource
{
    private readonly AdapterManager _adapters;
    public bool SupportsPush => false;
    private string? _selectedId;

    public AdapterConfigSource(AdapterManager adapters) { _adapters = adapters; }

    public IDisposable? Subscribe(Action<JsonNode?> callback) => null;

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        var id = query?.Extra?["id"]?.ToString() ?? _selectedId;
        _selectedId = id;
        if (string.IsNullOrEmpty(id))
            return Task.FromResult(new DataResult { Data = new JsonObject() });

        var cfg = _adapters.GetConfigById(id);
        if (cfg == null)
            return Task.FromResult(new DataResult { Data = new JsonObject() });

        var s = cfg.Settings;
        return Task.FromResult(new DataResult
        {
            Data = new JsonObject
            {
                ["ws_url"] = s["wsUrl"]?.ToString() ?? s["WsUrl"]?.ToString() ?? s["ws_url"]?.ToString() ?? "",
                ["http_url"] = s["httpUrl"]?.ToString() ?? s["HttpUrl"]?.ToString() ?? s["http_url"]?.ToString() ?? "",
                ["token"] = s["token"]?.ToString() ?? s["Token"]?.ToString() ?? "",
                ["http_token"] = s["httpToken"]?.ToString() ?? s["HttpToken"]?.ToString() ?? s["http_token"]?.ToString() ?? "",
                ["filter_mode"] = s["filterMode"]?.ToString() ?? s["FilterMode"]?.ToString() ?? s["filter_mode"]?.ToString() ?? "none",
                ["bot_names"] = FormatBotNames(s),
                ["filter_list"] = FormatFilterList(s),
                // File 适配器：优先读新 key（camelCase），回退旧 key
                ["input_dir"] = s["baseDir"]?.ToString() ?? s["input_dir"]?.ToString() ?? "",
                ["output_dir"] = s["outputDir"]?.ToString() ?? s["output_dir"]?.ToString() ?? "",
                ["poll_ms"] = s["pollIntervalMs"]?.ToString() ?? s["poll_ms"]?.ToString() ?? s["PollIntervalMs"]?.ToString() ?? "2000",
                // Http 适配器字段（对齐 HttpBridgeConfig；token 已在上方共用）
                ["port"] = s["port"]?.ToString() ?? s["Port"]?.ToString() ?? "9876",
                ["default_channel"] = s["defaultChannel"]?.ToString() ?? s["default_channel"]?.ToString() ?? "http_debug",
                ["channel_prefix"] = s["channelPrefix"]?.ToString() ?? s["channel_prefix"]?.ToString() ?? "http_",
                ["burst_timeout_ms"] = s["burstTimeoutMs"]?.ToString() ?? s["burst_timeout_ms"]?.ToString() ?? "30000",
                ["settle_checks"] = s["settleChecks"]?.ToString() ?? s["settle_checks"]?.ToString() ?? "3",
                // Icalingua 适配器字段（对齐 IcalinguaConfig：server/privateKey）
                ["server"] = s["server"]?.ToString() ?? s["Server"]?.ToString() ?? "",
                ["private_key"] = s["privateKey"]?.ToString() ?? s["PrivateKey"]?.ToString() ?? s["private_key"]?.ToString() ?? ""
            }
        });
    }

    private static string FormatBotNames(Newtonsoft.Json.Linq.JObject s)
    {
        var val = s["botNames"] ?? s["BotNames"] ?? s["bot_names"];
        if (val is Newtonsoft.Json.Linq.JArray arr)
            return string.Join(", ", arr.Select(x => x.ToString()));
        return val?.ToString() ?? "";
    }

    private static string FormatFilterList(Newtonsoft.Json.Linq.JObject s)
    {
        var wl = s["whitelist"] ?? s["Whitelist"];
        var bl = s["blacklist"] ?? s["Blacklist"];
        var filterMode = s["filterMode"]?.ToString() ?? s["FilterMode"]?.ToString() ?? "";
        var target = filterMode == "blacklist" ? bl : wl;
        if (target is Newtonsoft.Json.Linq.JArray arr)
            return string.Join("\n", arr.Select(x => x.ToString()));
        return "";
    }

    /// <summary>从 Settings 中按优先级取旧值（保留已有配置值）</summary>
    private static string PickOld(Newtonsoft.Json.Linq.JObject s, params string[] keys)
    {
        foreach (var k in keys)
        {
            var v = s[k]?.ToString();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        return "";
    }

    public Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
    {
        var id = _selectedId;
        if (string.IsNullOrEmpty(id)) return Task.FromResult(new ActionResult { Success = false, Message = "未选择实例" });
        if (data == null) return Task.FromResult(new ActionResult { Success = false, Message = "缺少配置数据" });

        var cfg = _adapters.GetConfigById(id);
        if (cfg == null) return Task.FromResult(new ActionResult { Success = false, Message = "配置不存在" });

        var s = cfg.Settings;
        // OneBot 字段（统一 camelCase，清理旧 PascalCase/snake_case 键）
        s["wsUrl"] = data["ws_url"]?.ToString() ?? PickOld(s, "wsUrl", "WsUrl", "ws_url");
        s["httpUrl"] = data["http_url"]?.ToString() ?? PickOld(s, "httpUrl", "HttpUrl", "http_url");
        s["token"] = data["token"]?.ToString() ?? PickOld(s, "token", "Token");
        s["httpToken"] = data["http_token"]?.ToString() ?? PickOld(s, "httpToken", "HttpToken", "http_token");
        s["filterMode"] = data["filter_mode"]?.ToString() ?? PickOld(s, "filterMode", "FilterMode", "filter_mode");
        var botNamesStr = data["bot_names"]?.ToString() ?? "";
        s["botNames"] = new Newtonsoft.Json.Linq.JArray(
            botNamesStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        s.Remove("BotNames"); s.Remove("bot_names");
        if (data["filter_mode"] != null || data["filter_list"] != null)
        {
            var filterListStr = data["filter_list"]?.ToString() ?? "";
            var filterArr = new Newtonsoft.Json.Linq.JArray(
                filterListStr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim())
                    .Where(line => !string.IsNullOrEmpty(line)));
            if (data["filter_mode"]?.ToString() == "blacklist")
            {
                s["blacklist"] = filterArr;
                s.Remove("Blacklist");
            }
            else if (data["filter_mode"]?.ToString() == "whitelist")
            {
                s["whitelist"] = filterArr;
                s.Remove("Whitelist");
            }
        }
        s.Remove("WsUrl"); s.Remove("ws_url");
        s.Remove("Token");
        s.Remove("FilterMode"); s.Remove("filter_mode");
        // File 字段（对齐 AdapterFactory：baseDir / outputDir / pollIntervalMs）
        if (data["input_dir"] != null) { s["baseDir"] = data["input_dir"]!.ToString(); s.Remove("input_dir"); }
        if (data["output_dir"] != null) { s["outputDir"] = data["output_dir"]!.ToString(); s.Remove("output_dir"); }
        if (data["poll_ms"] != null) { s["pollIntervalMs"] = data["poll_ms"]!.ToString(); s.Remove("poll_ms"); s.Remove("PollIntervalMs"); }
        // Http 适配器字段（对齐 HttpBridgeConfig：port/defaultChannel/channelPrefix/burstTimeoutMs/settleChecks）
        if (data["port"] != null) { s["port"] = data["port"]!.ToString(); s.Remove("Port"); }
        if (data["default_channel"] != null) { s["defaultChannel"] = data["default_channel"]!.ToString(); s.Remove("default_channel"); s.Remove("DefaultChannel"); }
        if (data["channel_prefix"] != null) { s["channelPrefix"] = data["channel_prefix"]!.ToString(); s.Remove("channel_prefix"); s.Remove("ChannelPrefix"); }
        if (data["burst_timeout_ms"] != null) { s["burstTimeoutMs"] = data["burst_timeout_ms"]!.ToString(); s.Remove("burst_timeout_ms"); s.Remove("BurstTimeoutMs"); }
        if (data["settle_checks"] != null) { s["settleChecks"] = data["settle_checks"]!.ToString(); s.Remove("settle_checks"); s.Remove("SettleChecks"); }
        // Icalingua 适配器字段（对齐 IcalinguaConfig：server/privateKey）
        if (data["server"] != null) { s["server"] = data["server"]!.ToString(); s.Remove("Server"); }
        if (data["private_key"] != null) { s["privateKey"] = data["private_key"]!.ToString(); s.Remove("private_key"); s.Remove("PrivateKey"); }
        // 官方 QQ 机器人字段（对齐 QQOfficialConfig）
        if (data["app_id"] != null) { s["appId"] = data["app_id"]!.ToString(); s.Remove("AppId"); s.Remove("app_id"); }
        if (data["app_secret"] != null) { s["appSecret"] = data["app_secret"]!.ToString(); s.Remove("AppSecret"); s.Remove("app_secret"); }
        else if (string.IsNullOrEmpty(s["appSecret"]?.ToString())) s["appSecret"] = PickOld(s, "AppSecret", "appSecret");
        if (data["intents"] != null) { s["intents"] = data["intents"]!.ToString(); s.Remove("Intents"); s.Remove("intents"); }
        if (data["enable_c2c"] != null) { s["enableC2C"] = data["enable_c2c"]!.ToString().ToLowerInvariant() == "true"; s.Remove("EnableC2C"); }
        if (data["enable_group"] != null) { s["enableGroup"] = data["enable_group"]!.ToString().ToLowerInvariant() == "true"; s.Remove("EnableGroup"); }
        if (data["enable_guild"] != null) { s["enableGuild"] = data["enable_guild"]!.ToString().ToLowerInvariant() == "true"; s.Remove("EnableGuild"); }
        if (data["map_openid"] != null) { s["mapOpenIdToNumber"] = data["map_openid"]!.ToString().ToLowerInvariant() == "true"; s.Remove("MapOpenIdToNumber"); }
        if (data["max_msg_seq"] != null) { s["maxMsgSeq"] = data["max_msg_seq"]!.ToString(); s.Remove("MaxMsgSeq"); s.Remove("max_msg_seq"); }

        _adapters.UpdateConfig(cfg);
        // 显式提示：配置已持久化，但运行中的实例不会自动重建。
        return Task.FromResult(new ActionResult
        {
            Success = true,
            Message = "配置已保存；对运行中的适配器需禁用后重新启用才会重建连接"
        });
    }
}

internal class ActionExecSource : IDataSource
{
    private readonly AdapterManager _adapters;
    private readonly string _actionName;
    public bool SupportsPush => false;
    private string? _selectedId;
    private JsonNode? _lastData;

    public ActionExecSource(AdapterManager adapters, string actionName)
    {
        _adapters = adapters;
        _actionName = actionName;
    }

    public IDisposable? Subscribe(Action<JsonNode?> callback) => null;

    public Task<DataResult> FetchAsync(DataQuery? query = null, CancellationToken ct = default)
    {
        var id = query?.Extra?["id"]?.ToString() ?? _selectedId;
        if (id != _selectedId) _lastData = null; // 切换实例清除旧结果
        _selectedId = id;
        return Task.FromResult(new DataResult { Data = _lastData ?? new JsonObject() });
    }

    public async Task<ActionResult> SubmitAsync(string action, JsonNode? data = null, CancellationToken ct = default)
    {
        var id = _selectedId;
        if (string.IsNullOrEmpty(id)) return new ActionResult { Success = false, Message = "未选择适配器实例" };
        if (data == null) return new ActionResult { Success = false, Message = "缺少请求数据" };

        var adapter = _adapters.GetAdapterById(id);
        if (adapter == null) return new ActionResult { Success = false, Message = "适配器实例不存在" };

        var paramObj = data["params"] as JsonObject;
        var parameters = new Dictionary<string, string>();
        if (paramObj != null)
        {
            foreach (var kv in paramObj)
                parameters[kv.Key] = kv.Value?.ToString() ?? "";
        }

        AgentCoreProcessor.Adapter.ActionResult execResult;
        try
        {
            execResult = await adapter.ExecuteActionAsync(_actionName, parameters);
        }
        catch (Exception ex)
        {
            _lastData = new JsonObject { ["_error"] = ex.Message };
            return new ActionResult { Success = false, Message = ex.Message };
        }

        if (!execResult.Success)
        {
            _lastData = new JsonObject { ["_error"] = execResult.Error ?? "执行失败" };
            return new ActionResult { Success = false, Message = execResult.Error ?? "执行失败" };
        }

        _lastData = new JsonObject { ["_result"] = execResult.Result ?? "OK" };
        return new ActionResult { Success = true, Message = "执行完成" };
    }
}

internal class ActionDisposable : IDisposable
{
    private readonly Action _action;
    public ActionDisposable(Action action) => _action = action;
    public void Dispose() => _action();
}
