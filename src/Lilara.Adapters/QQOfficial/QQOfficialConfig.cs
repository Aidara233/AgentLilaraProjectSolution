namespace AgentCoreProcessor.Adapter
{
    /// <summary>
    /// 官方 QQ 机器人（q.qq.com）适配器配置。
    /// 凭据为 AppID + AppSecret，通过 /app/getAppAccessToken 换取 access_token（TTL 7200s）。
    /// </summary>
    public class QQOfficialConfig
    {
        /// <summary>机器人 AppID（开放平台管理端获取）。</summary>
        public string AppId { get; set; } = "";

        /// <summary>机器人 AppSecret。</summary>
        public string AppSecret { get; set; } = "";

        /// <summary>
        /// 事件 Intents 位掩码。默认 1&lt;&lt;25（群聊@ + 单聊 + 好友事件）。
        /// 频道场景需自行加 1&lt;&lt;30（AT_MESSAGE_CREATE）；私域全量消息加 1&lt;&lt;9。
        /// </summary>
        public long Intents { get; set; } = 1L << 25;

        /// <summary>分片下标。单连接固定 [0,1]。</summary>
        public int ShardIndex { get; set; } = 0;

        /// <summary>分片总数。单连接固定 1。</summary>
        public int ShardCount { get; set; } = 1;

        /// <summary>是否接收单聊消息（C2C_MESSAGE_CREATE）。</summary>
        public bool EnableC2C { get; set; } = true;

        /// <summary>是否接收群聊@消息（GROUP_AT_MESSAGE_CREATE）。</summary>
        public bool EnableGroup { get; set; } = true;

        /// <summary>是否接收频道@消息（AT_MESSAGE_CREATE，需 intents 含 1&lt;&lt;30）。</summary>
        public bool EnableGuild { get; set; } = false;

        /// <summary>token 提前刷新窗口（秒）。官方建议在到期前 60s 内刷新。</summary>
        public int TokenRefreshAheadSeconds { get; set; } = 120;

        /// <summary>心跳抖动比例：实际间隔 = heartbeat_interval * (1 - jitter)。</summary>
        public double HeartbeatJitter { get; set; } = 0.1;

        /// <summary>最大重连延迟（毫秒）。</summary>
        public int MaxReconnectDelayMs { get; set; } = 30000;

        /// <summary>被动回复同一条消息的 msg_seq 上限。超过后放弃（官方同 msg_id+seq 重复会失败）。</summary>
        public int MaxMsgSeq { get; set; } = 5;

        /// <summary>是否把群聊用户的 openid 映射成稳定数字 ID（用于兼容只认数字 ID 的下游）。</summary>
        public bool MapOpenIdToNumber { get; set; } = false;

        /// <summary>频道 ID 前缀：群聊用 group_，单聊用 private_，频道用 guild_。</summary>
        public string GroupChannelPrefix { get; set; } = "group_";
        public string PrivateChannelPrefix { get; set; } = "private_";
        public string GuildChannelPrefix { get; set; } = "guild_";
    }
}
