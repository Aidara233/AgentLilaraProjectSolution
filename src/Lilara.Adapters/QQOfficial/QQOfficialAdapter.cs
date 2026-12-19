using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgentCoreProcessor.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AgentCoreProcessor.Adapter
{
    /// <summary>
    /// 官方 QQ 机器人（q.qq.com）适配器。
    /// <para>
    /// 连接：AppID/AppSecret → /app/getAppAccessToken → GET /gateway → WSS 长连接 →
    ///       Op10 Hello → Op2 Identify → Op1 心跳（带 s）→ Dispatch 事件。
    /// 断线：保存 session_id + s，重连后 Op6 Resume 补发遗漏事件；Invalid Session 则清空重登。
    /// 入站：C2C_MESSAGE_CREATE / GROUP_AT_MESSAGE_CREATE / AT_MESSAGE_CREATE → IncomingMessage。
    /// 出站：POST /v2/users/{openid}/messages 或 /v2/groups/{group_openid}/messages，被动回复带 msg_id/msg_seq。
    /// </para>
    /// 注意：官方 Bot 被动回复窗口为群聊 5 分钟、单聊 60 分钟；主动消息自 2025-04 起已下线，
    /// 因此本适配器只在收到入站消息后记录 reply token，超时未回复则发送失败（不伪造成功）。
    /// </summary>
    public class QQOfficialAdapter : IAdapter
    {
        public string Id { get; }
        public string Platform => "qq";
        public string? BotPlatformId => botUserId;
        public event Action<IncomingMessage>? OnMessageReceived;

        private readonly QQOfficialConfig config;
        private readonly HttpClient http = new();
        private readonly ConcurrentDictionary<string, ReplyContext> replyContexts = new();
        private const int MaxReplyContexts = 500;
        private const int MaxRecvBuffer = 1024 * 1024;

        private ClientWebSocket? ws;
        private CancellationTokenSource? cts;
        private Task? receiveTask;
        private Task? heartbeatTask;
        private string? accessToken;
        private DateTime tokenExpiresAt = DateTime.MinValue;
        private string? sessionId;
        private long lastSeq;
        private bool identified;
        private string? botUserId;
        private int reconnectCount;
        private string? lastError;
        private DateTime? lastErrorAt;
        private AdapterConnectionState connectionState = AdapterConnectionState.Stopped;
        private DateTime? startedAt;
        private DateTime? lastMessageSentAt;
        private DateTime? lastMessageReceivedAt;
        private long messagesSent;
        private long messagesReceived;

        /// <summary>被动回复凭据：按频道记录最近一条入站消息的 msg_id / event_id 与序号。</summary>
        private sealed class ReplyContext
        {
            public required string MsgId;
            public required string EventId;
            /// <summary>原始 openid（数字映射模式下用于出站还原）。</summary>
            public string? RawOpenId;
            public int Seq;
            public DateTime ReceivedAt;
        }

        public QQOfficialAdapter(string id, QQOfficialConfig config)
        {
            Id = id;
            this.config = config ?? new QQOfficialConfig();
        }

        // ── 生命周期 ──

        public async Task StartAsync(CancellationToken ct = default)
        {
            startedAt = DateTime.Now;
            connectionState = AdapterConnectionState.Connecting;
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                await EnsureTokenAsync(cts.Token);
                await ConnectAndIdentifyAsync(cts.Token);
                connectionState = AdapterConnectionState.Connected;
                Signal.Event(LogGroup.Adapter, "官方QQ机器人已连接", new { id = Id, appId = config.AppId });
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                lastErrorAt = DateTime.Now;
                connectionState = AdapterConnectionState.Reconnecting;
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人首次连接失败", new { id = Id, error = ex.Message });
            }

            receiveTask = RunReceiveLoopWithReconnectAsync(cts.Token);
        }

        public async Task StopAsync()
        {
            connectionState = AdapterConnectionState.Stopped;
            cts?.Cancel();
            try
            {
                if (ws?.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "stop", CancellationToken.None);
            }
            catch { /* 停止时忽略关闭异常 */ }
            ws?.Dispose();
            ws = null;
            if (receiveTask != null)
            {
                try { await receiveTask; } catch { /* 已取消 */ }
            }
            heartbeatTask = null;
        }

        public AdapterStatus GetStatus() => new()
        {
            Id = Id,
            Platform = Platform,
            Enabled = connectionState != AdapterConnectionState.Stopped,
            State = connectionState,
            StartedAt = startedAt,
            LastMessageSentAt = lastMessageSentAt,
            LastMessageReceivedAt = lastMessageReceivedAt,
            MessagesSent = Interlocked.Read(ref messagesSent),
            MessagesReceived = Interlocked.Read(ref messagesReceived),
            ReconnectCount = reconnectCount,
            LastError = lastError,
            LastErrorAt = lastErrorAt
        };

        // ── Token ──

        private async Task EnsureTokenAsync(CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(accessToken) && DateTime.UtcNow < tokenExpiresAt) return;

            var body = new JObject
            {
                ["appId"] = config.AppId,
                ["clientSecret"] = config.AppSecret
            };
            using var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(QQOfficialProtocol.ApiBase + QQOfficialProtocol.TokenPath, content, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"获取 access_token 失败 HTTP {(int)resp.StatusCode}: {TruncateLog(text)}");

            var json = JObject.Parse(text);
            var token = json["access_token"]?.ToString();
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException($"获取 access_token 响应缺少 access_token: {TruncateLog(text)}");

            var expiresIn = json["expires_in"]?.Value<int>() ?? 7200;
            accessToken = token;
            // 提前刷新，留足余量
            tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(30, expiresIn - config.TokenRefreshAheadSeconds));
            Signal.Event(LogGroup.Adapter, "官方QQ机器人 token 已刷新",
                new { id = Id, expiresIn = expiresIn });
        }

        private async Task<string> GetGatewayAsync(CancellationToken ct)
        {
            await EnsureTokenAsync(ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, QQOfficialProtocol.ApiBase + QQOfficialProtocol.GatewayPath);
            req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + accessToken);
            using var resp = await http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"获取网关失败 HTTP {(int)resp.StatusCode}: {TruncateLog(text)}");
            var url = JObject.Parse(text)["url"]?.ToString();
            return string.IsNullOrEmpty(url) ? QQOfficialProtocol.DefaultGateway : url;
        }

        // ── WebSocket 连接与重连 ──

        private async Task ConnectAndIdentifyAsync(CancellationToken ct)
        {
            var gateway = await GetGatewayAsync(ct);
            ws?.Dispose();
            ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(gateway), ct);

            // Op10 Hello
            var hello = await ReceiveFrameAsync(ct);
            if (hello?["op"]?.Value<int>() != QQOfficialProtocol.OpHello)
                throw new InvalidOperationException($"期望 Op10 Hello，实际收到 op={hello?["op"]}");

            var interval = hello["d"]?["heartbeat_interval"]?.Value<int>() ?? 45000;
            await EnsureTokenAsync(ct);

            if (identified && !string.IsNullOrEmpty(sessionId))
            {
                await SendFrameAsync(QQOfficialProtocol.Resume(accessToken!, sessionId, lastSeq), ct);
            }
            else
            {
                await SendFrameAsync(QQOfficialProtocol.Identify(
                    accessToken!, config.Intents, config.ShardIndex, config.ShardCount), ct);
            }

            heartbeatTask = RunHeartbeatLoopAsync(interval, ct);
        }

        private async Task RunReceiveLoopWithReconnectAsync(CancellationToken ct)
        {
            var delay = 1000;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ReceiveLoopAsync(ct);
                    // 正常退出（服务端 Op7 Reconnect）也走重连
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    lastErrorAt = DateTime.Now;
                    Signal.Warn(LogGroup.Adapter, "官方QQ机器人接收循环异常", new { id = Id, error = ex.Message });
                }

                if (ct.IsCancellationRequested) break;
                connectionState = AdapterConnectionState.Reconnecting;
                reconnectCount++;
                heartbeatTask = null;
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { break; }
                delay = Math.Min(delay * 2, config.MaxReconnectDelayMs);

                try
                {
                    await ConnectAndIdentifyAsync(ct);
                    connectionState = AdapterConnectionState.Connected;
                    lastError = null;
                    delay = 1000;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    lastErrorAt = DateTime.Now;
                }
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var payload = await ReceiveFrameAsync(ct);
                if (payload == null) break;
                await HandlePayloadAsync(payload, ct);
            }
        }

        private async Task HandlePayloadAsync(JObject payload, CancellationToken ct)
        {
            var op = payload["op"]?.Value<int>() ?? -1;
            switch (op)
            {
                case QQOfficialProtocol.OpHeartbeatAck:
                    return;

                case QQOfficialProtocol.OpReconnect:
                    // 服务端要求重连：保留 session 走 Resume
                    Signal.Event(LogGroup.Adapter, "官方QQ机器人收到重连指令", new { id = Id });
                    return;

                case QQOfficialProtocol.OpInvalidSession:
                    // session 失效：清空后重新 Identify
                    sessionId = null;
                    identified = false;
                    lastSeq = 0;
                    return;

                case QQOfficialProtocol.OpHello:
                    // 重连时重新收到 Hello，忽略（ConnectAndIdentifyAsync 已消费首个 Hello）
                    return;

                case QQOfficialProtocol.OpDispatch:
                    var s = payload["s"]?.Value<long>();
                    if (s.HasValue) lastSeq = Math.Max(lastSeq, s.Value);
                    var eventType = payload["t"]?.ToString() ?? "";
                    var d = payload["d"] as JObject;
                    if (d == null) return;

                    switch (eventType)
                    {
                        case QQOfficialProtocol.EvtReady:
                            sessionId = d["session_id"]?.ToString();
                            botUserId = d["user"]?["id"]?.ToString();
                            identified = true;
                            Signal.Event(LogGroup.Adapter, "官方QQ机器人鉴权成功",
                                new { id = Id, sessionId = sessionId, botId = botUserId });
                            break;

                        case QQOfficialProtocol.EvtResumed:
                            identified = true;
                            Signal.Event(LogGroup.Adapter, "官方QQ机器人会话恢复", new { id = Id, seq = lastSeq });
                            break;

                        case QQOfficialProtocol.EvtC2CMessageCreate:
                            if (config.EnableC2C) HandleC2CMessage(payload, d);
                            break;

                        case QQOfficialProtocol.EvtGroupAtMessageCreate:
                            if (config.EnableGroup) HandleGroupMessage(payload, d, fromAtEvent: true);
                            break;

                        // 群聊「全量消息」模式：群里每条消息都推这条（含 @ 与不 @ 的），是否 @ 机器人看 mentions[].is_you
                        case QQOfficialProtocol.EvtGroupMessageCreate:
                            if (config.EnableGroup) HandleGroupMessage(payload, d, fromAtEvent: false);
                            break;

                        case QQOfficialProtocol.EvtAtMessageCreate:
                            if (config.EnableGuild) HandleGuildMessage(payload, d);
                            break;
                    }
                    break;
            }
        }

        private async Task RunHeartbeatLoopAsync(int intervalMs, CancellationToken ct)
        {
            // 官方建议加随机抖动，避免同一时刻大量心跳
            var jitter = Math.Max(0, Math.Min(1, config.HeartbeatJitter));
            var rand = new Random();
            try
            {
                while (!ct.IsCancellationRequested && ws?.State == WebSocketState.Open)
                {
                    var jittered = (int)(intervalMs * (1 - jitter * rand.NextDouble()));
                    await Task.Delay(Math.Max(1000, jittered), ct);
                    var seq = lastSeq > 0 ? lastSeq : (long?)null;
                    await SendFrameAsync(QQOfficialProtocol.Heartbeat(seq), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人心跳异常", new { id = Id, error = ex.Message });
            }
        }

        // ── 入站消息 ──

        private void HandleC2CMessage(JObject payload, JObject d)
        {
            var openId = d["author"]?["user_openid"]?.ToString();
            if (string.IsNullOrEmpty(openId)) return;

            var msgId = d["id"]?.ToString() ?? "";
            var eventId = payload["id"]?.ToString() ?? "";
            var channelId = config.PrivateChannelPrefix + NormalizeId(openId);
            var content = QQOfficialProtocol.CleanContent(d["content"]?.ToString());
            if (string.IsNullOrWhiteSpace(content) && d["attachments"] is not JArray) return;

            TrackReplyContext(channelId, msgId, eventId, openId);
            messagesReceived++;
            lastMessageReceivedAt = DateTime.Now;

            OnMessageReceived?.Invoke(new IncomingMessage
            {
                Platform = "qq",
                PlatformUserId = NormalizeId(openId),
                ChannelId = channelId,
                Content = content,
                AdapterId = Id,
                DisplayName = ShortId(openId),
                Nickname = ShortId(openId),
                PlatformMessageId = msgId,
                IsPrivate = true,
                IsMentioned = true,
                Time = ParseTimestamp(d["timestamp"]),
                Attachments = ParseAttachments(d["attachments"] as JArray)
            });
        }

        private void HandleGroupMessage(JObject payload, JObject d, bool fromAtEvent)
        {
            var groupOpenId = d["group_openid"]?.ToString();
            var author = d["author"] as JObject;
            var memberOpenId = author?["member_openid"]?.ToString();
            if (string.IsNullOrEmpty(groupOpenId) || string.IsNullOrEmpty(memberOpenId)) return;

            // 全量模式下其他机器人（含自己）的消息也会推过来，不回机器人，避免互相对话死循环
            if (author?["bot"]?.Value<bool>() == true) return;

            var msgId = d["id"]?.ToString() ?? "";
            // GROUP_AT 与 GROUP_MESSAGE 在平台侧可能同时推同一条消息，按 msg_id 去重
            if (!string.IsNullOrEmpty(msgId) && !recentGroupMsgIds.TryAdd(msgId, DateTime.UtcNow)) return;
            TrimRecentGroupMsgIds();

            var eventId = payload["id"]?.ToString() ?? "";
            var channelId = config.GroupChannelPrefix + NormalizeId(groupOpenId);
            var content = QQOfficialProtocol.CleanContent(d["content"]?.ToString());
            if (string.IsNullOrWhiteSpace(content) && d["attachments"] is not JArray) return;

            // GROUP_AT 事件本身就是 @ 机器人触发；全量模式看 mentions 里 is_you / scope=all
            var isMentioned = fromAtEvent || QQOfficialProtocol.MentionsBot(d["mentions"]);

            TrackReplyContext(channelId, msgId, eventId, groupOpenId);
            messagesReceived++;
            lastMessageReceivedAt = DateTime.Now;

            var nickname = author?["member_nickname"]?.ToString();
            if (string.IsNullOrWhiteSpace(nickname)) nickname = author?["username"]?.ToString();

            OnMessageReceived?.Invoke(new IncomingMessage
            {
                Platform = "qq",
                PlatformUserId = NormalizeId(memberOpenId),
                ChannelId = channelId,
                Content = content,
                AdapterId = Id,
                DisplayName = string.IsNullOrWhiteSpace(nickname) ? ShortId(memberOpenId) : nickname,
                Nickname = string.IsNullOrWhiteSpace(nickname) ? ShortId(memberOpenId) : nickname,
                PlatformMessageId = msgId,
                IsPrivate = false,
                IsMentioned = isMentioned,
                MentionedPlatformIds = QQOfficialProtocol.ParseMentions(d["mentions"]),
                Time = ParseTimestamp(d["timestamp"]),
                Attachments = ParseAttachments(d["attachments"] as JArray)
            });
        }

        private readonly ConcurrentDictionary<string, DateTime> recentGroupMsgIds = new();

        /// <summary>去重表只保留最近 5 分钟，防长期运行膨胀。</summary>
        private void TrimRecentGroupMsgIds()
        {
            if (recentGroupMsgIds.Count < 512) return;
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var kv in recentGroupMsgIds)
                if (kv.Value < cutoff) recentGroupMsgIds.TryRemove(kv.Key, out _);
        }

        private void HandleGuildMessage(JObject payload, JObject d)
        {
            var guildId = d["guild_id"]?.ToString();
            var channelIdRaw = d["channel_id"]?.ToString();
            var authorId = d["author"]?["id"]?.ToString();
            if (string.IsNullOrEmpty(authorId) || string.IsNullOrEmpty(channelIdRaw)) return;

            var msgId = d["id"]?.ToString() ?? "";
            var eventId = payload["id"]?.ToString() ?? "";
            var channelId = config.GuildChannelPrefix + channelIdRaw;
            var content = QQOfficialProtocol.CleanContent(d["content"]?.ToString());
            if (string.IsNullOrWhiteSpace(content)) return;

            TrackReplyContext(channelId, msgId, eventId, channelIdRaw);
            messagesReceived++;
            lastMessageReceivedAt = DateTime.Now;

            OnMessageReceived?.Invoke(new IncomingMessage
            {
                Platform = "qq",
                PlatformUserId = authorId,
                ChannelId = channelId,
                Content = content,
                AdapterId = Id,
                DisplayName = d["author"]?["username"]?.ToString() ?? ShortId(authorId),
                Nickname = d["author"]?["username"]?.ToString(),
                PlatformMessageId = msgId,
                IsPrivate = false,
                IsMentioned = true,
                Time = ParseTimestamp(d["timestamp"]),
                Attachments = ParseAttachments(d["attachments"] as JArray)
            });
        }

        private void TrackReplyContext(string channelId, string msgId, string eventId, string? rawOpenId)
        {
            if (string.IsNullOrEmpty(msgId) && string.IsNullOrEmpty(eventId)) return;
            if (replyContexts.Count >= MaxReplyContexts)
            {
                // 清掉最旧的条目
                foreach (var old in replyContexts.OrderBy(kv => kv.Value.ReceivedAt).Take(50))
                    replyContexts.TryRemove(old.Key, out _);
            }
            replyContexts[channelId] = new ReplyContext
            {
                MsgId = msgId,
                EventId = eventId,
                RawOpenId = rawOpenId,
                Seq = 0,
                ReceivedAt = DateTime.Now
            };
        }

        // ── 出站消息 ──

        public async Task<string?> SendMessageAsync(OutgoingMessage message)
        {
            // 纯媒体消息（Content 为空但带附件）也要发送；无文本无附件才放弃
            var hasMedia = message.Attachments?.Any(a => !string.IsNullOrEmpty(a.LocalPath)
                && File.Exists(a.LocalPath)) == true;
            if (string.IsNullOrWhiteSpace(message.Content) && !hasMedia) return null;

            string url;
            var channelId = message.ChannelId;
            if (channelId.StartsWith(config.GroupChannelPrefix, StringComparison.Ordinal))
            {
                var openId = RestoreId(channelId, config.GroupChannelPrefix);
                url = QQOfficialProtocol.GroupMessageUrl(openId);
            }
            else if (channelId.StartsWith(config.PrivateChannelPrefix, StringComparison.Ordinal))
            {
                var openId = RestoreId(channelId, config.PrivateChannelPrefix);
                url = QQOfficialProtocol.C2CMessageUrl(openId);
            }
            else if (channelId.StartsWith(config.GuildChannelPrefix, StringComparison.Ordinal))
            {
                url = QQOfficialProtocol.ChannelMessageUrl(channelId[config.GuildChannelPrefix.Length..]);
            }
            else
            {
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人出站频道前缀不匹配", new { id = Id, channelId });
                return null;
            }

            // 官方协议只有文本正文，@ 与引用在 content 内表达；按 segment 顺序拼文本
            var content = BuildOutgoingText(message);

            await EnsureTokenAsync(CancellationToken.None);
            replyContexts.TryGetValue(channelId, out var ctx);
            var msgSeq = ctx != null ? ++ctx.Seq : 1;
            if (msgSeq > config.MaxMsgSeq)
            {
                lastError = $"频道 {channelId} 被动回复序号超过上限 {config.MaxMsgSeq}";
                lastErrorAt = DateTime.Now;
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人放弃超限回复", new { id = Id, channelId, msgSeq });
                return null;
            }
            var eventIdForReply = string.IsNullOrEmpty(ctx?.MsgId) ? ctx?.EventId : null;

            // 富媒体：有本地附件时先上传获取 file_info（msg_type=7），一次只发一个媒体
            JObject payload;
            if (hasMedia)
            {
                var attach = message.Attachments!.First(a => !string.IsNullOrEmpty(a.LocalPath) && File.Exists(a.LocalPath));
                var fileInfo = await UploadMediaAsync(url, attach, channelId);
                if (fileInfo == null) return null;
                payload = QQOfficialProtocol.BuildMediaPayload(fileInfo, ctx?.MsgId, eventIdForReply, msgSeq);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(content)) return null;
                payload = QQOfficialProtocol.BuildTextPayload(content, ctx?.MsgId, eventIdForReply, msgSeq);
            }
            using var body = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = body
            };
            req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + accessToken);
            using var resp = await http.SendAsync(req, CancellationToken.None);
            var text = await resp.Content.ReadAsStringAsync(CancellationToken.None);
            if (!resp.IsSuccessStatusCode)
            {
                lastError = $"发送消息失败 HTTP {(int)resp.StatusCode}: {TruncateLog(text)}";
                lastErrorAt = DateTime.Now;
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人发送失败", new { id = Id, error = lastError });
                return null;
            }

            var json = JObject.Parse(text);
            // 官方返回 { id, timestamp }；code 字段存在且非 0 视为失败
            var code = json["code"]?.Value<int>();
            if (code.HasValue && code.Value != 0)
            {
                lastError = $"发送消息返回错误码 {code}: {TruncateLog(text)}";
                lastErrorAt = DateTime.Now;
                return null;
            }

            messagesSent++;
            lastMessageSentAt = DateTime.Now;
            return json["id"]?.ToString();
        }

        private static string BuildOutgoingText(OutgoingMessage message)
        {
            var sb = new StringBuilder();
            if (message.Segments is { Count: > 0 })
            {
                foreach (var seg in message.Segments)
                {
                    switch (seg.Type)
                    {
                        case SegmentType.Text:
                            sb.Append(seg.Text);
                            break;
                        case SegmentType.At:
                            sb.Append("<@").Append(seg.AtPlatformId).Append('>');
                            break;
                        case SegmentType.Reply:
                            // 官方用 msg_id 字段表达引用，不写进正文
                            break;
                        case SegmentType.Image:
                            // 富媒体需先上传获取 file_info，本版降级为路径提示（不伪造成功）
                            sb.Append("[图片]");
                            break;
                    }
                }
            }
            else
            {
                sb.Append(message.Content);
            }
            return sb.ToString().Trim();
        }

        // ── 适配器动作（adapter_action / recall / 群信息）──

        // 频道参数：绝大多数群接口共用；channel_id 留空时自动取最近群频道
        private static readonly List<ActionParam> ChannelParam = new()
        {
            new() { Name = "channel_id", Label = "频道名(留空用当前群)", Type = "text", Required = false }
        };

        public List<AdapterAction> GetAvailableActions() => new()
        {
            new AdapterAction { Name = "recall", Label = "撤回消息",
                Description = "撤回消息（群：本机器人为管理员可撤他人、普通成员只能撤自己；仅 2 分钟内；单聊可撤自己发的）",
                Params = new List<ActionParam> {
                    new() { Name = "message_id", Label = "消息ID", Required = true },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "get_group_info", Label = "查询群信息",
                Description = "获取群基本信息（群名/成员数等）", Params = ChannelParam },
            new AdapterAction { Name = "get_bot_state", Label = "查询机器人群内状态",
                Description = "获取机器人在群内的状态（是否管理员/被禁言等）", Params = ChannelParam },
            new AdapterAction { Name = "get_announces", Label = "查询群公告",
                Description = "获取群公告列表", Params = ChannelParam },
            new AdapterAction { Name = "get_user_info", Label = "查询用户信息",
                Description = "获取指定 openid 的用户基本信息（昵称等）",
                Params = new List<ActionParam> { new() { Name = "user_openid", Label = "用户OpenID", Required = true } } },
            new AdapterAction { Name = "get_restrict", Label = "查询群禁言状态",
                Description = "查询全员禁言配置与被禁言成员列表（需机器人为群管理员）", Params = ChannelParam },
            new AdapterAction { Name = "set_restrict", Label = "设置群成员禁言",
                Description = "禁言/解禁成员（需群管理员，最长30天，只能操作普通成员）。members_json=[{\"op\":\"add|update|del\",\"member_openid\":\"...\",\"mute_expire_at\":\"RFC3339\"}]",
                Params = new List<ActionParam> {
                    new() { Name = "members_json", Label = "成员禁言JSON数组", Required = true },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "get_join_requests", Label = "查询入群申请",
                Description = "拉取入群申请列表（需群管理员）",
                Params = new List<ActionParam> {
                    new() { Name = "cursor", Label = "分页游标(可选)", Required = false },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "approve_join", Label = "审批入群申请",
                Description = "通过/拒绝入群申请（需群管理员）",
                Params = new List<ActionParam> {
                    new() { Name = "member_openid", Label = "申请人OpenID", Required = true },
                    new() { Name = "op", Label = "approve通过/decline拒绝", Required = true },
                    new() { Name = "join_request_id", Label = "申请ID(可选)", Required = false },
                    new() { Name = "reject_reason", Label = "拒绝理由(可选)", Required = false },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "list_join_strategies", Label = "查询入群审批策略",
                Description = "查询入群自动审批策略列表", Params = new List<ActionParam>() },
            new AdapterAction { Name = "get_members", Label = "查询群成员列表",
                Description = "获取群成员列表（官方内邀能力，普通机器人可能返回无权限 11253）",
                Params = new List<ActionParam> {
                    new() { Name = "cursor", Label = "分页游标(可选)", Required = false },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "get_member", Label = "查询群成员信息",
                Description = "获取单个群成员信息（官方内邀能力）",
                Params = new List<ActionParam> {
                    new() { Name = "member_openid", Label = "成员OpenID", Required = true },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "remove_members", Label = "移出群成员",
                Description = "批量移出群成员（官方内邀能力，需群主开启权限）",
                Params = new List<ActionParam> {
                    new() { Name = "member_openids_json", Label = "成员OpenID的JSON数组", Required = true },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "blacklist", Label = "群黑名单操作",
                Description = "查询/操作群黑名单（官方内邀能力）。op 留空=查询；add/del=操作，配 member_openids_json",
                Params = new List<ActionParam> {
                    new() { Name = "op", Label = "留空查询/add加入/del移出", Required = false },
                    new() { Name = "member_openids_json", Label = "成员OpenID的JSON数组", Required = false },
                    new() { Name = "channel_id", Label = "频道名(留空用当前)", Required = false } } },
            new AdapterAction { Name = "get_bot_self", Label = "查询机器人详情",
                Description = "获取本机器人信息（昵称/头像等），无需参数", Params = new List<ActionParam>() },
            new AdapterAction { Name = "get_bot_guilds", Label = "查询机器人频道列表",
                Description = "获取机器人加入的频道列表", Params = new List<ActionParam>() },
            new AdapterAction { Name = "qq_api", Label = "通用官方API",
                Description = "调用任意官方REST接口。method=GET/POST/PUT/PATCH/DELETE，path=完整路径如 /v2/groups/xxx/info（ApiBase 自动补全），body_json=请求体JSON。用于上述快捷动作未覆盖的接口（菜单/面板/审批策略/分享链接/频道管理等）",
                Params = new List<ActionParam> {
                    new() { Name = "method", Label = "HTTP方法", Required = true },
                    new() { Name = "path", Label = "接口路径(以/开头)", Required = true },
                    new() { Name = "body_json", Label = "请求体JSON(可选)", Required = false } } }
        };

        public async Task<ActionResult> ExecuteActionAsync(string action, Dictionary<string, string> parameters)
        {
            try
            {
                await EnsureTokenAsync(CancellationToken.None);
                switch (action.ToLowerInvariant())
                {
                    case "recall":
                        return await DoRecallAsync(parameters);
                    case "get_group_info":
                        return await DoGetAsync(ResolveGroupActionUrl(parameters, QQOfficialProtocol.GroupInfoUrl), "群信息");
                    case "get_bot_state":
                        return await DoGetAsync(ResolveGroupActionUrl(parameters, QQOfficialProtocol.GroupBotStateUrl), "机器人群内状态");
                    case "get_announces":
                        return await DoGetAsync(ResolveGroupActionUrl(parameters, QQOfficialProtocol.GroupAnnouncesUrl), "群公告");
                    case "get_user_info":
                    {
                        if (!Param(parameters, "user_openid", out var uid)) return Missing("user_openid");
                        return await DoGetAsync(QQOfficialProtocol.UserInfoUrl(uid), "用户信息");
                    }
                    case "get_restrict":
                        return await DoGetAsync(ResolveGroupActionUrl(parameters, QQOfficialProtocol.RestrictChatUrl), "群禁言状态");
                    case "set_restrict":
                    {
                        if (!Param(parameters, "members_json", out var members)) return Missing("members_json");
                        var url = ResolveGroupActionUrl(parameters, QQOfficialProtocol.RestrictChatUrl);
                        if (url == null) return NoGroup();
                        return await DoRequestAsync(HttpMethod.Post, url, JObject.Parse("{\"members\":" + members + "}"), "设置群禁言");
                    }
                    case "get_join_requests":
                    {
                        var url = ResolveGroupActionUrl(parameters, QQOfficialProtocol.JoinRequestListUrl);
                        if (url == null) return NoGroup();
                        if (Param(parameters, "cursor", out var cur)) url += "?cursor=" + Uri.EscapeDataString(cur);
                        return await DoGetAsync(url, "入群申请列表");
                    }
                    case "approve_join":
                    {
                        if (!Param(parameters, "member_openid", out var member)) return Missing("member_openid");
                        if (!Param(parameters, "op", out var op)) return Missing("op");
                        var url = ResolveGroupActionUrl(parameters, (g) => QQOfficialProtocol.ApprovalJoinRequestUrl(g, member));
                        if (url == null) return NoGroup();
                        var body = new JObject { ["op"] = op };
                        if (Param(parameters, "join_request_id", out var jrid)) body["join_request_id"] = jrid;
                        if (Param(parameters, "reject_reason", out var reason)) body["reject_reason"] = reason;
                        return await DoRequestAsync(HttpMethod.Post, url, body, "入群申请审批");
                    }
                    case "list_join_strategies":
                        return await DoGetAsync(QQOfficialProtocol.JoinApprovalStrategyUrl(), "入群审批策略列表");
                    case "get_members":
                    {
                        var url = ResolveGroupActionUrl(parameters, g => QQOfficialProtocol.GroupMembersUrl(g));
                        if (url == null) return NoGroup();
                        if (Param(parameters, "cursor", out var cur)) url += "?cursor=" + Uri.EscapeDataString(cur);
                        return await DoGetAsync(url, "群成员列表");
                    }
                    case "get_member":
                    {
                        if (!Param(parameters, "member_openid", out var member)) return Missing("member_openid");
                        return await DoGetAsync(ResolveGroupActionUrl(parameters, (g) => QQOfficialProtocol.GroupMembersUrl(g, member)), "群成员信息");
                    }
                    case "remove_members":
                    {
                        if (!Param(parameters, "member_openids_json", out var ids)) return Missing("member_openids_json");
                        var url = ResolveGroupActionUrl(parameters, QQOfficialProtocol.BatchRemoveMembersUrl);
                        if (url == null) return NoGroup();
                        return await DoRequestAsync(HttpMethod.Post, url, JObject.Parse("{\"member_openids\":" + ids + "}"), "移出群成员");
                    }
                    case "blacklist":
                    {
                        var url = ResolveGroupActionUrl(parameters, QQOfficialProtocol.MemberBlacklistUrl);
                        if (url == null) return NoGroup();
                        if (!Param(parameters, "op", out var op) || string.IsNullOrWhiteSpace(op))
                            return await DoGetAsync(url, "群黑名单");
                        if (!Param(parameters, "member_openids_json", out var ids)) return Missing("member_openids_json");
                        var body = new JObject { ["op"] = op, ["member_openids"] = JArray.Parse(ids) };
                        return await DoRequestAsync(HttpMethod.Post, url, body, "群黑名单操作");
                    }
                    case "get_bot_self":
                        return await DoGetAsync(QQOfficialProtocol.BotSelfUrl(), "机器人详情");
                    case "get_bot_guilds":
                        return await DoGetAsync(QQOfficialProtocol.BotGuildsUrl(), "机器人频道列表");
                    case "qq_api":
                    {
                        if (!Param(parameters, "method", out var methodRaw)) return Missing("method");
                        if (!Param(parameters, "path", out var path)) return Missing("path");
                        var method = new HttpMethod(methodRaw.ToUpperInvariant());
                        // 仅允许官方域名下的相对路径，防止被诱导请求外部地址
                        if (!path.StartsWith("/", StringComparison.Ordinal)) path = "/" + path;
                        var url = QQOfficialProtocol.ApiBase + path;
                        JObject? body = null;
                        if (Param(parameters, "body_json", out var bodyJson) && !string.IsNullOrWhiteSpace(bodyJson))
                            body = JObject.Parse(bodyJson);
                        return await DoRequestAsync(method, url, body, "通用官方API");
                    }
                    default:
                        return new ActionResult { Success = false, Error = $"官方QQ机器人不支持动作: {action}" };
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                lastErrorAt = DateTime.Now;
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人动作执行失败", new { id = Id, action, error = ex.Message });
                return new ActionResult { Success = false, Error = ex.Message };
            }
        }

        private string? ResolveGroupActionUrl(Dictionary<string, string> parameters,
            Func<string, string> urlBuilder)
        {
            var channelId = parameters.TryGetValue("channel_id", out var c) && !string.IsNullOrWhiteSpace(c)
                ? c.Trim()
                : replyContexts.Keys.LastOrDefault(k => k.StartsWith(config.GroupChannelPrefix, StringComparison.Ordinal));
            if (string.IsNullOrEmpty(channelId) || !channelId.StartsWith(config.GroupChannelPrefix, StringComparison.Ordinal))
                return null;
            return urlBuilder(RestoreId(channelId, config.GroupChannelPrefix));
        }

        private async Task<ActionResult> DoRecallAsync(Dictionary<string, string> parameters)
        {
            if (!parameters.TryGetValue("message_id", out var msgId) || string.IsNullOrWhiteSpace(msgId))
                return new ActionResult { Success = false, Error = "缺少 message_id" };

            var channelId = parameters.TryGetValue("channel_id", out var c) && !string.IsNullOrWhiteSpace(c)
                ? c.Trim()
                : replyContexts.Keys.LastOrDefault();
            if (string.IsNullOrEmpty(channelId))
                return new ActionResult { Success = false, Error = "无法确定频道，请传 channel_id" };

            string url;
            if (channelId.StartsWith(config.GroupChannelPrefix, StringComparison.Ordinal))
                url = QQOfficialProtocol.GroupRecallUrl(RestoreId(channelId, config.GroupChannelPrefix), msgId.Trim());
            else if (channelId.StartsWith(config.PrivateChannelPrefix, StringComparison.Ordinal))
                url = QQOfficialProtocol.C2CRecallUrl(RestoreId(channelId, config.PrivateChannelPrefix), msgId.Trim());
            else
                return new ActionResult { Success = false, Error = "频道前缀不匹配（撤回仅支持群/单聊）" };

            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + accessToken);
            using var resp = await http.SendAsync(req, CancellationToken.None);
            var text = await resp.Content.ReadAsStringAsync(CancellationToken.None);
            if (!resp.IsSuccessStatusCode)
                return new ActionResult { Success = false, Error = $"撤回失败 HTTP {(int)resp.StatusCode}: {TruncateLog(text)}" };
            Signal.Event(LogGroup.Adapter, "官方QQ机器人消息已撤回", new { id = Id, channelId, msgId });
            return new ActionResult { Success = true, Result = "已撤回" };
        }

        private static bool Param(Dictionary<string, string> p, string key, out string value)
        {
            value = p.TryGetValue(key, out var v) ? v?.Trim() ?? "" : "";
            return !string.IsNullOrEmpty(value);
        }

        private static ActionResult Missing(string key) =>
            new() { Success = false, Error = $"缺少参数 {key}" };

        private static ActionResult NoGroup() =>
            new() { Success = false, Error = "无法确定群频道，请传 channel_id" };

        private async Task<ActionResult> DoGetAsync(string? url, string label) =>
            await DoRequestAsync(HttpMethod.Get, url, null, label);

        /// <summary>通用官方 API 请求：带 token，可选 JSON body，按 err_code 判成败。</summary>
        private async Task<ActionResult> DoRequestAsync(HttpMethod method, string? url, JObject? body, string label)
        {
            if (string.IsNullOrEmpty(url)) return NoGroup();
            using var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + accessToken);
            if (body != null)
                req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req, CancellationToken.None);
            var text = await resp.Content.ReadAsStringAsync(CancellationToken.None);
            if (!resp.IsSuccessStatusCode)
                return new ActionResult { Success = false, Error = $"{label}失败 HTTP {(int)resp.StatusCode}: {TruncateLog(text)}" };
            // 官方错误用 err_code 表达（HTTP 仍 200）；code 非 0 也视为失败
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    var json = JObject.Parse(text);
                    var errCode = json["err_code"]?.Value<int>() ?? json["code"]?.Value<int>();
                    if (errCode.HasValue && errCode.Value != 0)
                        return new ActionResult { Success = false, Error = $"{label}返回错误码 {errCode}: {TruncateLog(text)}" };
                }
                catch (JsonException) { /* 非 JSON（如 204 无包体），原样返回 */ }
            }
            return new ActionResult { Success = true, Result = string.IsNullOrEmpty(text) ? "{}" : text };
        }

        /// <summary>上传本地媒体到 QQ 获取 file_info（base64 直传，≤5MB）。单聊/群聊端点隔离。</summary>
        private async Task<string?> UploadMediaAsync(string messageUrl, MessageAttachment attach, string channelId)
        {
            try
            {
                var bytes = File.ReadAllBytes(attach.LocalPath!);
                if (bytes.Length > 5 * 1024 * 1024)
                {
                    lastError = "媒体文件超过 5MB，官方直传上限（分片上传暂未实现）";
                    lastErrorAt = DateTime.Now;
                    Signal.Warn(LogGroup.Adapter, "官方QQ机器人媒体过大", new { id = Id, bytes = bytes.Length });
                    return null;
                }

                // messageUrl 形如 .../v2/groups/{id}/messages 或 .../v2/users/{id}/messages
                // 上传端点是同前缀的 /files
                var uploadUrl = messageUrl.EndsWith("/messages", StringComparison.Ordinal)
                    ? messageUrl[..^"/messages".Length] + "/files"
                    : null;
                if (uploadUrl == null) return null;

                var fileType = QQOfficialProtocol.GuessFileType(attach.LocalPath!);
                var body = new JObject
                {
                    ["file_type"] = fileType,
                    ["file_name"] = Path.GetFileName(attach.LocalPath),
                    ["file_data"] = Convert.ToBase64String(bytes),
                    ["srv_send_msg"] = false
                };
                using var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using var req = new HttpRequestMessage(HttpMethod.Post, uploadUrl)
                {
                    Content = content
                };
                req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + accessToken);
                using var resp = await http.SendAsync(req, CancellationToken.None);
                var text = await resp.Content.ReadAsStringAsync(CancellationToken.None);
                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"媒体上传失败 HTTP {(int)resp.StatusCode}: {TruncateLog(text)}";
                    lastErrorAt = DateTime.Now;
                    return null;
                }
                var json = JObject.Parse(text);
                var fileInfo = json["file_info"]?.ToString();
                if (string.IsNullOrEmpty(fileInfo))
                {
                    lastError = $"媒体上传响应缺少 file_info: {TruncateLog(text)}";
                    lastErrorAt = DateTime.Now;
                    return null;
                }
                Signal.Event(LogGroup.Adapter, "官方QQ机器人媒体已上传", new { id = Id, channelId, fileType, bytes = bytes.Length });
                return fileInfo;
            }
            catch (Exception ex)
            {
                lastError = $"媒体上传异常: {ex.Message}";
                lastErrorAt = DateTime.Now;
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人媒体上传异常", new { id = Id, error = ex.Message });
                return null;
            }
        }

        // ── 工具方法 ──

        private string NormalizeId(string openId) =>
            config.MapOpenIdToNumber ? QQOfficialProtocol.OpenIdToNumber(openId).ToString() : openId;

        /// <summary>openid 太长，显示时截短成前 8 位便于辨识。</summary>
        private static string ShortId(string id) =>
            string.IsNullOrEmpty(id) ? "" : (id.Length <= 8 ? id : id[..8]);

        private string RestoreId(string channelId, string prefix)
        {
            var id = channelId[prefix.Length..];
            if (!config.MapOpenIdToNumber) return id;
            // 数字映射不可逆：出站时从最近的 replyContext 无法还原 openid，
            // 因此在 TrackReplyContext 里已经保存原始 openid 到 context（见下方字段）。
            return replyContexts.TryGetValue(channelId, out var ctx) && !string.IsNullOrEmpty(ctx.RawOpenId)
                ? ctx.RawOpenId
                : id;
        }

        /// <summary>
        /// 把 QQ 推送的时间戳解析为明确的 UTC DateTime（Kind=Utc）。
        /// 全链路约定「存储 UTC / 展示转本地」，这里若返回 Kind=Unspecified 或本地墙钟，
        /// 入库时会被 NormalizeToUtc 当成 UTC 原样存下，展示时再 +8 → 消息时间快 8 小时。
        /// </summary>
        private static DateTime ParseTimestamp(JToken? token)
        {
            if (token == null) return DateTime.UtcNow;
            if (token is JValue v && v.Type == JTokenType.Integer)
                // 官方推的是 UTC  Unix 毫秒戳；UtcDateTime 的 Kind=Utc（不能用 LocalDateTime）
                return DateTimeOffset.FromUnixTimeMilliseconds(v.Value<long>()).UtcDateTime;
            // 字符串形态：强制按 UTC 解析并归一化为 Utc，避免落到本地墙钟
            return DateTime.TryParse(token.ToString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : DateTime.UtcNow;
        }

        private static List<MessageAttachment>? ParseAttachments(JArray? arr)
        {
            if (arr == null || arr.Count == 0) return null;
            var list = new List<MessageAttachment>();
            foreach (var a in arr)
            {
                var url = a["url"]?.ToString();
                list.Add(new MessageAttachment
                {
                    Type = AttachmentType.Image,
                    SourceUrl = url,
                    FileName = a["filename"]?.ToString(),
                    FileSize = a["size"]?.Value<long>()
                });
            }
            return list;
        }

        private async Task<JObject?> ReceiveFrameAsync(CancellationToken ct)
        {
            if (ws == null || ws.State != WebSocketState.Open) return null;
            var buffer = new byte[MaxRecvBuffer];
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var text = Encoding.UTF8.GetString(ms.ToArray());
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JObject.Parse(text); }
            catch (JsonException ex)
            {
                Signal.Warn(LogGroup.Adapter, "官方QQ机器人 payload 解析失败",
                    new { id = Id, error = ex.Message, raw = TruncateLog(text, 200) });
                return null;
            }
        }

        private async Task SendFrameAsync(JObject payload, CancellationToken ct)
        {
            if (ws == null || ws.State != WebSocketState.Open)
                throw new InvalidOperationException("WebSocket 未连接");
            var bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }

        private static string TruncateLog(string? text, int max = 300)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= max ? text : text[..max] + "…";
        }
    }
}
