using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace AgentCoreProcessor.Adapter
{
    /// <summary>
    /// 官方 QQ 机器人网关常量与 payload 构造，依据 bot.q.qq.com/wiki/develop/api-v2 官方文档。
    /// </summary>
    internal static class QQOfficialProtocol
    {
        public const string ApiBase = "https://api.bot.qq.com";
        public const string TokenPath = "/app/getAppAccessToken";
        public const string GatewayPath = "/gateway";
        public const string GatewayBotPath = "/gateway/bot";
        public const string DefaultGateway = "wss://api.bot.qq.com/websocket/";

        // OpCode
        public const int OpDispatch = 0;
        public const int OpHeartbeat = 1;
        public const int OpIdentify = 2;
        public const int OpResume = 6;
        public const int OpReconnect = 7;
        public const int OpInvalidSession = 9;
        public const int OpHello = 10;
        public const int OpHeartbeatAck = 11;

        // 事件类型
        public const string EvtReady = "READY";
        public const string EvtResumed = "RESUMED";
        public const string EvtC2CMessageCreate = "C2C_MESSAGE_CREATE";
        public const string EvtGroupAtMessageCreate = "GROUP_AT_MESSAGE_CREATE";
        // 群聊「全量消息」模式：机器人开启接收所有群消息后，平台改推这条（含 @ 与未 @ 的）
        public const string EvtGroupMessageCreate = "GROUP_MESSAGE_CREATE";
        public const string EvtAtMessageCreate = "AT_MESSAGE_CREATE";
        public const string EvtDirectMessageCreate = "DIRECT_MESSAGE_CREATE";

        public static JObject Heartbeat(long? seq) => new()
        {
            ["op"] = OpHeartbeat,
            ["d"] = seq.HasValue ? new JValue(seq.Value) : JValue.CreateNull()
        };

        public static JObject Identify(string accessToken, long intents, int shardIndex, int shardCount) => new()
        {
            ["op"] = OpIdentify,
            ["d"] = new JObject
            {
                ["token"] = "QQBot " + accessToken,
                ["intents"] = intents,
                ["shard"] = new JArray(shardIndex, shardCount),
                ["properties"] = new JObject
                {
                    ["$os"] = "linux",
                    ["$browser"] = "agent-lilara",
                    ["$device"] = "agent-lilara"
                }
            }
        };

        public static JObject Resume(string accessToken, string sessionId, long seq) => new()
        {
            ["op"] = OpResume,
            ["d"] = new JObject
            {
                ["token"] = "QQBot " + accessToken,
                ["session_id"] = sessionId,
                ["seq"] = seq
            }
        };

        /// <summary>群消息端点：POST /v2/groups/{group_openid}/messages</summary>
        public static string GroupMessageUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/messages";

        /// <summary>单聊端点：POST /v2/users/{openid}/messages</summary>
        public static string C2CMessageUrl(string openId) =>
            $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/messages";

        /// <summary>频道端点：POST /channels/{channel_id}/messages</summary>
        public static string ChannelMessageUrl(string channelId) =>
            $"{ApiBase}/channels/{Uri.EscapeDataString(channelId)}/messages";

        /// <summary>撤回群聊消息：DELETE /v2/groups/{group_openid}/messages/{message_id}</summary>
        public static string GroupRecallUrl(string groupOpenId, string messageId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/messages/{Uri.EscapeDataString(messageId)}";

        /// <summary>撤回单聊消息：DELETE /v2/users/{user_openid}/messages/{message_id}</summary>
        public static string C2CRecallUrl(string openId, string messageId) =>
            $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/messages/{Uri.EscapeDataString(messageId)}";

        /// <summary>群聊富媒体上传：POST /v2/groups/{group_openid}/files</summary>
        public static string GroupFileUploadUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/files";

        /// <summary>单聊富媒体上传：POST /v2/users/{user_openid}/files</summary>
        public static string C2CFileUploadUrl(string openId) =>
            $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/files";

        /// <summary>获取群基本信息：GET /v2/groups/{group_openid}/info</summary>
        public static string GroupInfoUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/info";

        /// <summary>获取机器人群内状态：GET /v2/groups/{group_openid}/bot_state</summary>
        public static string GroupBotStateUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/bot_state";

        /// <summary>获取用户基本信息：GET /v2/users/{user_openid}/info</summary>
        public static string UserInfoUrl(string openId) =>
            $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/info";

        /// <summary>查询/设置群禁言：GET|POST /v2/groups/{group_openid}/restrict_chat_setting</summary>
        public static string RestrictChatUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/restrict_chat_setting";

        /// <summary>查询群公告：GET /v2/groups/{group_openid}/announces</summary>
        public static string GroupAnnouncesUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/announces";

        /// <summary>入群申请列表：GET /v2/groups/{group_openid}/join_request_list</summary>
        public static string JoinRequestListUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/join_request_list";

        /// <summary>入群申请审批：POST /v2/groups/{group_openid}/approval_join_request/{member_openid}</summary>
        public static string ApprovalJoinRequestUrl(string groupOpenId, string memberOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/approval_join_request/{Uri.EscapeDataString(memberOpenId)}";

        /// <summary>群成员列表/信息：GET /v2/groups/{group_openid}/members[/{member_openid}]（内邀白名单）</summary>
        public static string GroupMembersUrl(string groupOpenId, string? memberOpenId = null) =>
            memberOpenId == null
                ? $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/members"
                : $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/members/{Uri.EscapeDataString(memberOpenId)}";

        /// <summary>群成员批量移除：POST /v2/groups/{group_openid}/batch_remove_members（内邀白名单）</summary>
        public static string BatchRemoveMembersUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/batch_remove_members";

        /// <summary>群黑名单：GET|POST /v2/groups/{group_openid}/member_blacklist（内邀白名单）</summary>
        public static string MemberBlacklistUrl(string groupOpenId) =>
            $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/member_blacklist";

        /// <summary>入群自动审批策略（全局，非群路径）：/v2/groups/join_approval_strategy[/{id}][/{action}]</summary>
        public static string JoinApprovalStrategyUrl(string? strategyId = null, string? suffix = null)
        {
            var s = $"{ApiBase}/v2/groups/join_approval_strategy";
            if (!string.IsNullOrEmpty(strategyId)) s += "/" + Uri.EscapeDataString(strategyId);
            if (!string.IsNullOrEmpty(suffix)) s += "/" + suffix;
            return s;
        }

        /// <summary>机器人详情：GET /users/@me</summary>
        public static string BotSelfUrl() => $"{ApiBase}/users/@me";

        /// <summary>机器人频道列表：GET /users/@me/guilds</summary>
        public static string BotGuildsUrl() => $"{ApiBase}/users/@me/guilds";

        /// <summary>自定义菜单：GET|PUT /v2/menu</summary>
        public static string MenuUrl() => $"{ApiBase}/v2/menu";

        /// <summary>指令面板：/v2/panels[/{id}][/target]</summary>
        public static string PanelsUrl(string? panelId = null, bool target = false)
        {
            var s = $"{ApiBase}/v2/panels";
            if (!string.IsNullOrEmpty(panelId)) s += "/" + Uri.EscapeDataString(panelId);
            if (target) s += "/target";
            return s;
        }

        /// <summary>生成分享链接：POST /v2/generate_url_link</summary>
        public static string GenerateUrlLinkUrl() => $"{ApiBase}/v2/generate_url_link";

        /// <summary>
        /// 构造被动回复文本消息体。msg_id / event_id 二选一：优先 msg_id（对应入站 message.id），
        /// 无 msg_id 时退化为 event_id（payload.id）。同一 msg_id + msg_seq 重复发送会失败。
        /// </summary>
        public static JObject BuildTextPayload(string content, string? msgId, string? eventId, int msgSeq)
        {
            var p = new JObject
            {
                ["msg_type"] = 0,
                ["content"] = Truncate(content, 4500),
                ["msg_seq"] = Math.Max(1, msgSeq)
            };
            if (!string.IsNullOrEmpty(msgId)) p["msg_id"] = msgId;
            if (!string.IsNullOrEmpty(eventId)) p["event_id"] = eventId;
            return p;
        }

        /// <summary>
        /// 构造富媒体消息体（msg_type=7）。file_info 来自富媒体上传接口，含有效期需重新上传。
        /// </summary>
        public static JObject BuildMediaPayload(string fileInfo, string? msgId, string? eventId, int msgSeq)
        {
            var p = new JObject
            {
                ["msg_type"] = 7,
                ["media"] = new JObject { ["file_info"] = fileInfo },
                ["msg_seq"] = Math.Max(1, msgSeq)
            };
            if (!string.IsNullOrEmpty(msgId)) p["msg_id"] = msgId;
            if (!string.IsNullOrEmpty(eventId)) p["event_id"] = eventId;
            return p;
        }

        /// <summary>
        /// 依据扩展名推断官方 file_type：1 图片 / 2 视频 / 3 语音 / 4 文件。
        /// </summary>
        public static int GuessFileType(string path)
        {
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp") return 1;
            if (ext is ".mp4") return 2;
            if (ext is ".silk" or ".mp3" or ".wav" or ".ogg" or ".flac") return 3;
            return 4;
        }

        /// <summary>官方单条文本消息有长度上限，超限截断并标注。</summary>
        public static string Truncate(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= max ? text : text[..max] + "\n…（已截断）";
        }

        /// <summary>
        /// 把 openid（最长 32 字节十六进制串）稳定映射为正整数 ID。
        /// 用于下游只接受数字 ID 的场景；默认关闭。使用 SHA256 前 7 字节避免溢出 long。
        /// </summary>
        public static long OpenIdToNumber(string openId)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(openId));
            ulong v = 0;
            for (var i = 0; i < 7; i++) v = (v << 8) | hash[i];
            return (long)(v & 0x7FFFFFFFFFFFFFFFUL);
        }

        /// <summary>
        /// 全量模式 GROUP_MESSAGE_CREATE：判断这条群消息是否 @ 了机器人本体。
        /// 官方 mentions 元素带 is_you（是否为当前 bot），@全体成员时 scope=all。
        /// </summary>
        public static bool MentionsBot(JToken? mentions)
        {
            if (mentions is not JArray arr) return false;
            foreach (var m in arr)
            {
                if (m is not JObject obj) continue;
                if (obj["is_you"]?.Value<bool>() == true) return true;
                if (string.Equals(obj["scope"]?.ToString(), "all", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// 从入站消息的 mentions 中取出被 @ 的用户 openid 列表。
        /// 官方 payload 的 mentions 是数组，元素结构 { user_openid / member_openid / id }。
        /// </summary>
        public static List<string> ParseMentions(JToken? mentions)
        {
            var result = new List<string>();
            if (mentions is not JArray arr) return result;
            foreach (var m in arr)
            {
                var id = m["user_openid"]?.ToString()
                         ?? m["member_openid"]?.ToString()
                         ?? m["id"]?.ToString();
                if (!string.IsNullOrEmpty(id)) result.Add(id);
            }
            return result;
        }

        /// <summary>content 里的 &lt;@openid&gt; 提及标记，转成可读文本。</summary>
        public static string CleanContent(string? content)
        {
            if (string.IsNullOrEmpty(content)) return "";
            var text = content;
            // 官方群聊 @ 形如 <@openid>，单聊无此标记
            var start = 0;
            while (true)
            {
                var open = text.IndexOf("<@", start, StringComparison.Ordinal);
                if (open < 0) break;
                var close = text.IndexOf('>', open + 2);
                if (close < 0) break;
                text = text.Remove(open, close - open + 1).Insert(open, "@用户");
                start = open + 3;
            }
            return text.Trim();
        }
    }
}
