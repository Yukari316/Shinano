using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Host.Bot;
using Shinano.Infrastructure.ChatArchive;
using Shinano.Infrastructure.ChatArchive.Persistence;
using Shinano.Infrastructure.Hosting;
using Shinano.Infrastructure.Storage;

namespace Shinano.Host.Plugins.Capabilities;

/// <summary>宿主向插件提供的只读聊天记录与聊天媒体访问实现，按当前机器人账号查询账号归档表与 RustFS 聊天 bucket。</summary>
internal sealed class PluginChatArchive : IPluginChatArchive
{
    private readonly HostInfrastructure         _infrastructure;
    private readonly BotAccessor                _bot;
    private readonly ILogger<PluginChatArchive> _logger;

    /// <summary>创建能力对象。</summary>
    public PluginChatArchive(HostInfrastructure infrastructure, BotAccessor bot, ILogger<PluginChatArchive> logger)
    {
        _infrastructure = infrastructure;
        _bot            = bot;
        _logger         = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PluginChatMessage>> QueryGroupMessagesAsync(GroupChatQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        long selfId = _bot.SelfId;
        if (selfId == 0 || query.Limit <= 0) return [];

        IReadOnlyList<ChatMessageRecord> rows = await _infrastructure.ChatArchive.QueryGroupMessagesAsync(
            selfId,
            query.GroupId,
            query.SenderId,
            excludeSenderId: query.ExcludeBotMessages ? selfId : null,
            query.ExcludeMessageId,
            query.After is { } after ? (after.SentAt, after.RowId) : null,
            query.Before is { } before ? (before.SentAt, before.RowId) : null,
            query.From,
            query.To,
            query.Limit,
            query.TakeLatest,
            cancellationToken);
        return [.. rows.Select(ToPluginMessage)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PluginChatMessage>> GetGroupMessagesAroundAsync(
        long              groupId,
        long              anchorMessageId,
        int               beforeCount,
        int               afterCount,
        bool              excludeBotMessages,
        CancellationToken cancellationToken)
    {
        long selfId = _bot.SelfId;
        if (selfId == 0) return [];

        IReadOnlyList<ChatMessageRecord> rows = await _infrastructure.ChatArchive.GetGroupMessagesAroundAsync(
            selfId,
            groupId,
            anchorMessageId,
            Math.Max(0, beforeCount),
            Math.Max(0, afterCount),
            excludeSenderId: excludeBotMessages ? selfId : null,
            cancellationToken);
        return [.. rows.Select(ToPluginMessage)];
    }

    /// <inheritdoc />
    public async Task<PluginChatMessage?> FindLatestGroupMessageAsync(
        long              groupId,
        long              senderId,
        long?             excludeMessageId,
        CancellationToken cancellationToken)
    {
        long selfId = _bot.SelfId;
        if (selfId == 0) return null;

        ChatMessageRecord? row = await _infrastructure.ChatArchive.FindLatestGroupMessageAsync(
            selfId,
            groupId,
            senderId,
            excludeMessageId,
            cancellationToken);
        return row is null ? null : ToPluginMessage(row);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PluginChatMessage>> QueryPrivateMessagesAsync(PrivateChatQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        long selfId = _bot.SelfId;
        if (selfId == 0 || query.Limit <= 0) return [];

        IReadOnlyList<ChatMessageRecord> rows = await _infrastructure.ChatArchive.QueryPrivateMessagesAsync(
            selfId,
            query.FriendUserId,
            excludeSenderId: query.ExcludeBotMessages ? selfId : null,
            query.ExcludeMessageId,
            query.After is { } after ? (after.SentAt, after.RowId) : null,
            query.Before is { } before ? (before.SentAt, before.RowId) : null,
            query.From,
            query.To,
            query.Limit,
            query.TakeLatest,
            cancellationToken);
        return [.. rows.Select(ToPluginMessage)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PluginChatMessage>> GetPrivateMessagesAroundAsync(
        long              friendUserId,
        long              anchorMessageId,
        int               beforeCount,
        int               afterCount,
        bool              excludeBotMessages,
        CancellationToken cancellationToken)
    {
        long selfId = _bot.SelfId;
        if (selfId == 0) return [];

        IReadOnlyList<ChatMessageRecord> rows = await _infrastructure.ChatArchive.GetPrivateMessagesAroundAsync(
            selfId,
            friendUserId,
            anchorMessageId,
            Math.Max(0, beforeCount),
            Math.Max(0, afterCount),
            excludeSenderId: excludeBotMessages ? selfId : null,
            cancellationToken);
        return [.. rows.Select(ToPluginMessage)];
    }

    /// <inheritdoc />
    public async Task<PluginChatMediaStream?> OpenMediaAsync(long mediaId, CancellationToken cancellationToken)
    {
        if (mediaId <= 0 || !_infrastructure.StorageAvailability.IsAvailable) return null;

        try
        {
            StoredObject? stored = await _infrastructure.ChatMedia.OpenReadAsync(mediaId, cancellationToken);
            if (stored is null) return null;

            return new PluginChatMediaStream
            {
                Content   = stored.Content,
                MediaType = stored.ContentType,
                Size      = stored.Length
            };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "读取聊天媒体 {MediaId} 失败", mediaId);
            if (exception is HttpRequestException or IOException { InnerException: SocketException })
                await _infrastructure.StorageAvailability.ReportFailureAsync(exception);
            return null;
        }
    }

    private static PluginChatMessage ToPluginMessage(ChatMessageRecord row)
    {
        ChatArchiveFlags flags = (ChatArchiveFlags)row.ArchiveFlags;
        return new PluginChatMessage
        {
            RowId             = row.Id,
            SentAt            = row.SentAt,
            ConversationId    = row.ConversationId,
            SenderId          = row.SenderId,
            MessageId         = row.MessageId,
            Text              = row.Text,
            SegmentsJson      = row.Segments,
            HasMediaPending   = flags.HasFlag(ChatArchiveFlags.MediaPending),
            HasContentMissing = flags.HasFlag(ChatArchiveFlags.ContentMissing)
        };
    }
}
