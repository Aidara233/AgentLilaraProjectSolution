using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AgentCoreProcessor.Adapter;
using AgentCoreProcessor.Config;
using AgentCoreProcessor.Engine;
using AgentCoreProcessor.Logging;
using AgentCoreProcessor.WebUI.Services;
using AgentLilara.PluginSDK.Logging;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;

namespace AgentCoreProcessor
{
    class Program
    {
        private static async Task<int> Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = Encoding.UTF8;

            PathConfig.Load();
            AgentCoreProcessor.Tool.ToolRegistry.LoadConfig();

            // 日志系统初始化（早于其他服务，以便后续组件可以使用 Signal.*）
            var logStoragePath = PathConfig.DatabasePath;
            var logDb = new LogDatabase(logStoragePath);
            var spanTracker = new OpenSpanTracker();
            var tokenAggregator = new TokenAggregator(logDb);
            var logWriter = new LogWriter(logDb, spanTracker, tokenAggregator);
            var logQuery = new LogQuery(logDb);
            var logAccess = new LogAccessImpl(logWriter, logQuery, spanTracker, logDb);

            SignalContext.Init(logWriter, Logging.SignalConfig.Load(Path.Combine(PathConfig.LogPath, "signalconfig.json")).MinLevel);
            var startupSignal = Signal.Begin(LogGroup.Engine, "system:init", "程序启动", new { version = "1.0.0" });
            Signal.Event(LogGroup.Engine, "配置加载完成");

            // 内核接缝（默认 off）：只在显式配置 LILARA_SESSION_BRAIN=shadow 时旁路比较。
            // 配置非法会在这里抛出——不能静默退回，否则运维会以为影子在跑。
            Engine.Session.Brain.SessionBrainWiring.ConfigureFromEnvironment(PathConfig.StoragePath);

            var debug = Array.Exists(args, a => a == "--debug");
            var fileMode = Array.Exists(args, a => a == "--file");
            var testMode = Array.Exists(args, a => a == "--test");
            var qqMode = Array.Exists(args, a => a == "--qq");
            var testSend = Array.Exists(args, a => a == "--test-send");
            var muteMode = Array.Exists(args, a => a == "--mute");
            var devMode = Array.Exists(args, a => a == "--dev");

            // 事件总线
            var eventBus = new EventBus();

            // 适配器管理器
            var adapterManager = new AdapterManager(Path.Combine(PathConfig.StoragePath, "Adapter"), new AdapterFactory(PathConfig.StoragePath, new AdapterMediaStore(), ImageStorage.CopyToStorageAsync, AgentCoreProcessor.Util.TimeUtil.ToLocalSafe).Create);

            // 适配器
            FileAdapter? fileAdapter = null;

            if (fileMode || testMode)
            {
                var fileDir = Path.Combine(PathConfig.StoragePath, "FileAdapter");
                fileAdapter = new FileAdapter("file-test", fileDir, pollIntervalMs: 2000,
                    archive: ImageStorage.CopyToStorageAsync);
                adapterManager.RegisterAdapter(fileAdapter);
            }

            // 从配置目录加载适配器（--qq 保留为兼容，但正常模式也加载）
            // --debug/--dev 跳过：自包含环境，不连接外部平台
            if (!debug && !devMode)
            {
                adapterManager.LoadFromConfig();
            }

            // --dev 常驻调试：只启动 HttpBridge（复用运行时 http.json 配置），不连 QQ
            if (devMode)
            {
                HttpBridgeConfig? httpCfg = null;
                var httpPath = Path.Combine(PathConfig.StoragePath, "Adapter", "http.json");
                if (File.Exists(httpPath))
                {
                    try
                    {
                        var cfg = JsonConvert.DeserializeObject<AdapterInstanceConfig>(File.ReadAllText(httpPath));
                        httpCfg = cfg?.Settings?.ToObject<HttpBridgeConfig>();
                    }
                    catch { }
                }
                httpCfg ??= new HttpBridgeConfig();
                adapterManager.RegisterAdapter(new HttpBridgeAdapter("http", httpCfg, httpPath,
                    AgentCoreProcessor.Util.TimeUtil.ToLocalSafe));
                Console.WriteLine($"[dev] 自包含调试模式：HttpBridge http://localhost:{httpCfg.Port}（默认频道 {httpCfg.DefaultChannel}），不连接外部平台。用 LilaraConsoleClient 或 curl /api/send 驱动。");
            }

            // 主引擎
            var engine = new MasterEngine(adapterManager, eventBus, signalLogger: logAccess);
            if (muteMode)
                engine.MuteMode = true;

            // ProviderRegistry（在 InitAsync 前创建，以便 PluginLoader 可以注册插件 Provider）
            var providerRegistry = new AgentCoreProcessor.WebUI.Shell.ProviderRegistry();
            engine.ProviderRegistry = providerRegistry;
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.DashboardProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.EnginesProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.EngineDetailProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.SessionsProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.ChannelProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.VisionProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.DreamProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.ReviewProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.MemoryProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.AdapterProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.ConfigProvider(), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.ConsoleProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.TestProvider(), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.LogTraceProvider(), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.PluginsProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.LogsProvider(engine), builtIn: true);
            providerRegistry.Register(new AgentCoreProcessor.WebUI.Providers.CurrencyProvider(engine), builtIn: true);

            // 初始化数据库（建表 + Repository）+ 订阅事件总线
            try
            {
                await engine.InitAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[错误] 数据库初始化失败：{ex.Message}");
                if (debug) Console.WriteLine(ex);
                return 1;
            }

            var logCleanupService = new Logging.LogCleanupService(engine.ModelCallLogs);

            // --test-send [channelId] [message]：连接适配器并发送一条测试消息
            if (testSend)
            {
                var tsIdx = Array.FindIndex(args, a => a == "--test-send");
                var tsChannel = (tsIdx + 1 < args.Length && !args[tsIdx + 1].StartsWith("--"))
                    ? args[tsIdx + 1] : "private_1664093638";
                var tsContent = (tsIdx + 2 < args.Length && !args[tsIdx + 2].StartsWith("--"))
                    ? args[tsIdx + 2] : "Lilara 已上线，连接测试成功。";

                var qqAdapter = adapterManager.GetAdapter("qq");
                if (qqAdapter != null)
                {
                    await qqAdapter.StartAsync();
                    await Task.Delay(2000);
                    var status = qqAdapter.GetStatus();
                    if (status.State != AdapterConnectionState.Connected)
                    {
                        Console.WriteLine($"[test-send] 适配器未能连接 (状态: {status.State}, 错误: {status.LastError})");
                        await adapterManager.StopAllAsync();
                        return 1;
                    }
                }
                else
                {
                    Console.WriteLine("[test-send] 未找到 qq 平台适配器");
                    return 1;
                }
                var sendResult = await adapterManager.SendMessageAsync("qq", new OutgoingMessage
                {
                    ChannelId = tsChannel,
                    Content = tsContent
                });
                if (sendResult != null)
                    Console.WriteLine($"[test-send] 测试消息已发送 → {tsChannel} (msgId={sendResult})");
                else
                {
                    Console.WriteLine($"[test-send] 发送失败 → {tsChannel}（连接超时或 API 返回错误）");
                    await adapterManager.StopAllAsync();
                    return 1;
                }
                await adapterManager.StopAllAsync();
                return 0;
            }

            if (debug)
            {
                Console.WriteLine("[调试模式] 输入一条消息，处理完毕后自动退出。");
                Console.Write("> ");
                var input = Console.ReadLine();

                if (string.IsNullOrWhiteSpace(input))
                {
                    Console.WriteLine("[调试模式] 输入为空，退出。");
                    return 0;
                }

                var msg = new IncomingMessage
                {
                    Platform = "Console",
                    PlatformUserId = "debug-user",
                    ChannelId = "debug",
                    Content = input,
                    Time = DateTime.Now,
                    IsPrivate = true
                };

                try
                {
                    // debug 模式同步等待，直接调用消息路由
                    await engine.RouteMessageAsync(msg);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[调试模式] 异常详情：\n{ex}");
                }

                return 0;
            }

            if (testMode)
            {
                try
                {
                    // HTTP 桥接适配器（独立端口）：test 模式也启动，便于 curl / WS 交互调试
                    foreach (var httpAdapter in adapterManager.GetAllAdapters().OfType<Adapter.HttpBridgeAdapter>())
                        await httpAdapter.StartAsync();

                    // 解析超时参数
                    int timeoutSeconds = 60;
                    var timeoutIdx = Array.FindIndex(args, a => a == "--timeout");
                    if (timeoutIdx >= 0 && timeoutIdx + 1 < args.Length)
                        int.TryParse(args[timeoutIdx + 1], out timeoutSeconds);

                    // 解析消息间隔参数（秒）
                    int delaySec = 0;
                    var delayIdx = Array.FindIndex(args, a => a == "--delay");
                    if (delayIdx >= 0 && delayIdx + 1 < args.Length)
                        int.TryParse(args[delayIdx + 1], out delaySec);
                    int delayMs = delaySec * 1000;

                    // 读取 input 目录
                    int msgCount;
                    if (delayMs > 0)
                    {
                        msgCount = await fileAdapter!.ProcessInputWithDelayAsync(delayMs);
                    }
                    else
                    {
                        msgCount = fileAdapter!.ProcessInputOnce();
                    }
                    Console.WriteLine($"[test] 读取 {msgCount} 条输入消息{(delayMs > 0 ? $"（间隔 {delaySec}s）" : "")}");

                    if (msgCount == 0)
                    {
                        Console.WriteLine("[test] input 目录为空，无消息可处理。");
                        return 0;
                    }

                    Console.WriteLine("[test] 消息投递完成，等待处理...");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var deadline = TimeSpan.FromSeconds(timeoutSeconds);

                    // 等引擎开始工作（会话引擎就绪；express 会话化后频道响应由会话承载）
                    while (engine.GetActiveEngineCount("Session") == 0 && sw.Elapsed < deadline)
                        await Task.Delay(200);

                    // 等会话处理完成。会话处理完突发后回等待（IsBusy=false），
                    // 连续 5 次不忙确认稳定
                    var remainMs = (int)(deadline - sw.Elapsed).TotalMilliseconds;
                    if (remainMs > 0)
                        await Task.Delay(Math.Min(4000, remainMs));

                    int idleCount = 0;
                    while (idleCount < 5 && sw.Elapsed < deadline)
                    {
                        await Task.Delay(1000);
                        idleCount = engine.HasBusyWorker() ? 0 : idleCount + 1;
                    }

                    sw.Stop();
                    bool timedOut = idleCount < 4;

                    if (timedOut)
                    {
                        Console.WriteLine($"[test] 超时 ({timeoutSeconds}s)，部分引擎可能仍在运行");
                    }
                    else
                    {
                        Console.WriteLine($"[test] 处理完成 (耗时 {sw.Elapsed.TotalSeconds:F1}s)");
                    }

                    // 收集回复
                    var outputDir = Path.Combine(PathConfig.StoragePath, "FileAdapter", "output");
                    if (Directory.Exists(outputDir))
                    {
                        var replyFiles = Directory.GetFiles(outputDir, "*.txt")
                            .Where(f => !Path.GetFileName(f).StartsWith("000_"))
                            .OrderBy(f => Path.GetFileName(f))
                            .ToArray();

                        Console.WriteLine($"[test] === 回复 ({replyFiles.Length}条) ===");
                        foreach (var file in replyFiles)
                        {
                            var content = File.ReadAllText(file).TrimEnd();
                            Console.WriteLine($"[reply] {Path.GetFileName(file)}");
                            Console.WriteLine(content);
                            Console.WriteLine();
                        }
                    }

                    Console.WriteLine("[test] === 结束 ===");
                    return timedOut ? 1 : 0;
                }
                finally
                {
                    // --test 的会话是仿真产物：退出前全部标记 Completed 并落盘，释放频道占用，
                    // 避免残留 Running 会话阻塞下次验证（dev-ops 已知坑）。
                    try
                    {
                        // 伴随提取攒批收尾：把不足一批的尾巴也提取掉，不丢消息
                        var mind = engine.GetActiveEnginesSnapshot()
                            .OfType<AgentCoreProcessor.Engine.Mind.MindEngine>().FirstOrDefault();
                        var extractor = mind?.Extract.Express;
                        if (extractor != null && extractor.PendingCount > 0)
                        {
                            Console.WriteLine($"[test] 提取收尾：攒批 {extractor.PendingCount} 条");
                            await extractor.FlushAllAsync();
                            Console.WriteLine($"[test] 提取完成：累计 {extractor.ExtractCount} 批");
                        }

                        var sessionEngine = engine.GetActiveEnginesSnapshot()
                            .OfType<AgentCoreProcessor.Engine.Session.SessionEngine>().FirstOrDefault();
                        if (sessionEngine != null)
                            await sessionEngine.CompleteAllSessionsAsync("[test] 退出清理");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[test] 退出清理失败（不影响退出码）: {ex.Message}");
                    }
                }
            }

            // 正常模式：启动 Web 服务器 + 适配器
            var webConfig = WebConfig.Load();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                WebRootPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WebUI", "wwwroot")
            });

            builder.WebHost.UseStaticWebAssets();
            builder.WebHost.UseUrls($"http://0.0.0.0:{webConfig.Port}");
            builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);

            // 日志清理服务
            builder.Services.AddSingleton(logCleanupService);

            // 注册服务
            builder.Services.AddSingleton(eventBus);
            builder.Services.AddSingleton(engine);
            builder.Services.AddSingleton(adapterManager);
            builder.Services.AddSingleton(webConfig);
            builder.Services.AddSingleton<WebAuthService>();

            // 日志系统 DI 注册
            builder.Services.AddSingleton(logDb);
            builder.Services.AddSingleton(logWriter);
            builder.Services.AddSingleton(spanTracker);
            builder.Services.AddSingleton<ILogQuery>(logQuery);
            builder.Services.AddSingleton<ILogAccess>(logAccess);
            builder.Services.AddSingleton<ISignalLogger>(logAccess);
            builder.Services.AddSingleton(sp =>
            {
                var alertService = new WebUI.Services.AlertService();
                alertService.Register(new WebUI.Services.Alerts.EngineAlertProvider(engine));
                alertService.Register(new WebUI.Services.Alerts.MemoryAlertProvider());
                return alertService;
            });
            builder.Services.AddSingleton<WebUI.Services.SystemMonitor>();
            builder.Services.AddSingleton<LogStreamService>();
            builder.Services.AddSingleton<WebUI.Services.ModelLogService>();
            builder.Services.AddSingleton(sp =>
                new WebUI.Services.TokenStatsService(engine.ModelCallLogs));
            // LogTrace 页面是独立组件，数据服务必须与浏览会话/电路同作用域，
            // 单例会让多个标签页共享同一份 Trace 服务。
            builder.Services.AddScoped<AgentCoreProcessor.WebUI.Services.LogTraceService>();
            builder.Services.AddSingleton(providerRegistry);
            Signal.Event(LogGroup.Engine, "服务注册完成");

            builder.Services.AddRazorComponents()
                .AddInteractiveServerComponents();

            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options =>
                {
                    options.LoginPath = "/login";
                    options.ExpireTimeSpan = TimeSpan.FromDays(7);
                    options.Cookie.HttpOnly = true;
                    // HTTP 公网访问下 Always 会导致浏览器丢弃 Cookie，登录态无法保持。
                    // SameAsRequest：HTTP 时不带 secure，将来套 HTTPS 反代自动带上。
                    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                    options.Cookie.SameSite = SameSiteMode.Strict;
                });

            var app = builder.Build();

            logCleanupService.Start();

            app.UseStaticFiles();

            // 图片文件服务端点
            var imagesDir = System.IO.Path.Combine(PathConfig.StoragePath, "Images");
            app.MapGet("/images/{*path}", async (string path, HttpContext http) =>
            {
                var fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(imagesDir, path));
                // 防止目录穿越
                if (!fullPath.StartsWith(System.IO.Path.GetFullPath(imagesDir)))
                {
                    http.Response.StatusCode = 403;
                    return;
                }
                if (!System.IO.File.Exists(fullPath))
                {
                    http.Response.StatusCode = 404;
                    return;
                }
                var ext = System.IO.Path.GetExtension(fullPath).ToLowerInvariant();
                var contentType = ext switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".png" => "image/png",
                    ".gif" => "image/gif",
                    ".webp" => "image/webp",
                    _ => "application/octet-stream"
                };
                http.Response.ContentType = contentType;
                await http.Response.SendFileAsync(fullPath);
            });

            app.UseAuthentication();
            app.UseAuthorization();
            app.UseAntiforgery();

            // 登录端点（POST，表单提交用户名密码）
            app.MapPost("/api/auth/login", async (HttpContext http, WebAuthService auth) =>
            {
                var form = await http.Request.ReadFormAsync();
                var username = form["username"].ToString();
                var password = form["password"].ToString();

                if (auth.ValidateCredentials(username, password))
                {
                    var principal = auth.CreatePrincipal(username);
                    await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
                    http.Response.Redirect("/");
                }
                else
                {
                    http.Response.Redirect("/login?failed=true");
                }
            });

            // 登出端点
            app.MapPost("/api/auth/logout", async (HttpContext http) =>
            {
                await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                http.Response.Redirect("/login");
            });

            app.MapRazorComponents<AgentCoreProcessor.WebUI.Components.App>()
                .AddInteractiveServerRenderMode();

            // 适配器后台启动（ConsoleAdapter.StartAsync 会阻塞，不能 await）
            _ = Task.Run(() => adapterManager.StartAllAsync(debugMode: false));

            // 注册优雅退出钩子
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Register(() =>
            {
                Signal.Event(LogGroup.Engine, "进程退出信号");
                adapterManager.StopAllAsync().GetAwaiter().GetResult();
                engine.RequestStopAll();
                var allStopped = engine.WaitAllStoppedAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                if (!allStopped)
                {
                    var remaining = engine.GetAliveCount();
                    Signal.Error(LogGroup.Engine, "引擎强杀", new { remaining });
                }
                engine.ShutdownComponentsAsync().GetAwaiter().GetResult();
            });

            Console.WriteLine($"[WebUI] 管理面板: http://localhost:{webConfig.Port}");

            await app.RunAsync();

            // 关闭时释放日志系统
            startupSignal.Close(new { reason = "shutdown" });
            logWriter.Dispose();
            logDb.Dispose();

            return 0;
        }
    }
}
