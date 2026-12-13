using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetCord;
using NetCord.Gateway;
using NetCord.Hosting.Gateway;
using NetCord.Rest;
using qBitBotNew.Config;
using qBitBotNew.Helpers;
using qBitBotNew.Models;
using qBitBotNew.Persistence.Entities;
using qBitBotNew.Services;

namespace qBitBotNew.Handlers;

public sealed partial class MessageCreateHandler(
    ClaudeService claudeService,
    RateLimiterService rateLimiterService,
    FeedbackService feedbackService,
    GreetService greetService,
    RestClient restClient,
    GatewayClient gatewayClient,
    IOptions<BotConfig> botConfig,
    IHostApplicationLifetime lifetime,
    ILogger<MessageCreateHandler> logger) : IMessageCreateGatewayHandler
{
    public async ValueTask HandleAsync(Message message)
    {
        // Ignore bots and DMs
        if (message.Author.IsBot)
            return;

        if (message.GuildId is not { } guildId)
            return;

        var ct = lifetime.ApplicationStopping;
        var botUserId = gatewayClient.Id;

        // A human replying to — or @mentioning — someone permanently bars that person from
        // the greet offer. Once other users are engaged with them we never butt in, not on
        // this message and not on any later one they post.
        await SuppressGreetForEngagedUsersAsync(message, botUserId, ct);

        // Track new users so the GreetWorker can offer the bot to them after a quiet period.
        // The offer is one-shot per user: sending it (or any bot invocation touching them)
        // writes a permanent suppression row, so they're never tracked again.
        if (botConfig.Value.GreetEnabled
            && message.Author is GuildUser guildUser
            && guildUser.JoinedAt is { } joinedAt
            && DateTimeOffset.UtcNow - joinedAt < TimeSpan.FromHours(botConfig.Value.NewUserThresholdHours)
            && !await greetService.IsSuppressedAsync(message.Author.Id, ct))
        {
            greetService.TrackOrUpdate(message.Author.Id, message.ChannelId, message.Id);
        }

        // Check if this is a reply to the bot's message
        if (message.ReferencedMessage is { } referenced)
        {
            // Someone replying to the bot — continuation or invocation on behalf
            if (referenced.Author.Id == botUserId)
            {
                // Inside a bot thread the whole thread is the conversation — Discord only nests
                // one level of referenced_message, so the reply chain would lose most of it.
                if (await IsBotThreadAsync(message, ct))
                    await HandleThreadConversation(message, ct: ct);
                else
                    await HandleReplyToBot(message, referenced, ct);
                return;
            }

            // Someone @mentioning the bot while replying to another user — invocation on behalf
            if (IsBotMentioned(message, botUserId))
            {
                await HandleInvocationOnBehalf(message, referenced, ct);
                return;
            }
        }

        // Inside a thread the bot has previously responded in, a message continues the
        // conversation without an @mention when it comes from someone already in it. Threads
        // spawned by an earlier invocation are purpose-built for one issue, but people also talk
        // to each other there, and those messages aren't for the bot.
        if (await IsBotThreadAsync(message, ct))
        {
            // An un-pinged follow-up that turns out off-topic gets no reply: the user may not have
            // meant it for the bot, and a canned rejection on every chat line floods the thread.
            if (IsBotMentioned(message, botUserId))
                await HandleThreadConversation(message, ct: ct);
            else if (await IsThreadFollowUpAsync(message, ct))
                await HandleThreadConversation(message, isDirectInvocation: false, ct);
            else
                LogThreadMessageSkipped(message.Id, message.Author.Id);
            return;
        }

        if (IsBotMentioned(message, botUserId))
        {
            await HandleDirectMention(message, ct);
            return;
        }

        // No auto-response — bot only responds when explicitly invoked
    }

    // Permanently suppresses the greet for anyone this message engages with: the author of a
    // replied-to message, plus any @mentioned humans. Self-replies and self-mentions don't
    // count — the point is that *somebody else* is already talking to them.
    private async Task SuppressGreetForEngagedUsersAsync(Message message, ulong botUserId, CancellationToken ct)
    {
        if (!botConfig.Value.GreetEnabled)
            return;

        if (message.ReferencedMessage is { } refMsg
            && !refMsg.Author.IsBot
            && refMsg.Author.Id != message.Author.Id)
        {
            await greetService.SuppressAsync(refMsg.Author.Id, GreetSuppressionReason.HumanEngaged, ct);
        }

        foreach (var mentioned in message.MentionedUsers)
        {
            if (mentioned.IsBot || mentioned.Id == botUserId || mentioned.Id == message.Author.Id)
                continue;
            await greetService.SuppressAsync(mentioned.Id, GreetSuppressionReason.HumanEngaged, ct);
        }
    }

    // Channel-type cache so we don't issue a REST GetChannel for every message in a
    // channel whose type we've already determined.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, ChannelType> _channelTypeCache = new();

    private async Task<ChannelType?> ResolveChannelTypeAsync(Message message, CancellationToken ct)
    {
        if (message.Channel is { } cached)
        {
            // GuildThread inherits TextGuildChannel; check thread types first so the cache
            // entry is correct for the auto-reply branch.
            var type = cached switch
            {
                GuildThread t => t switch
                {
                    PublicGuildThread => ChannelType.PublicGuildThread,
                    PrivateGuildThread => ChannelType.PrivateGuildThread,
                    AnnouncementGuildThread => ChannelType.AnnouncementGuildThread,
                    _ => ChannelType.PublicGuildThread
                },
                AnnouncementGuildChannel => ChannelType.AnnouncementGuildChannel,
                TextGuildChannel => ChannelType.TextGuildChannel,
                _ => ChannelType.TextGuildChannel
            };
            _channelTypeCache[message.ChannelId] = type;
            return type;
        }

        if (_channelTypeCache.TryGetValue(message.ChannelId, out var hit))
            return hit;

        try
        {
            var fetched = await restClient.GetChannelAsync(message.ChannelId, null, ct);
            // Channel.Type lives on UnknownChannel only — use type matching to derive it.
            ChannelType resolved = fetched switch
            {
                GuildThread => ChannelType.PublicGuildThread,
                AnnouncementGuildChannel => ChannelType.AnnouncementGuildChannel,
                TextGuildChannel => ChannelType.TextGuildChannel,
                _ => ChannelType.TextGuildChannel
            };
            _channelTypeCache[message.ChannelId] = resolved;
            return resolved;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> IsThreadChannelAsync(Message message, CancellationToken ct)
    {
        var type = await ResolveChannelTypeAsync(message, ct);
        return type is ChannelType.PublicGuildThread
                    or ChannelType.PrivateGuildThread
                    or ChannelType.AnnouncementGuildThread;
    }

    private async Task HandleReplyToBot(Message message, RestMessage botMessage, CancellationToken ct = default)
    {
        var budget = await rateLimiterService.CheckBudgetAsync(message.Author.Id, ct);
        if (!budget.Allowed)
        {
            await NotifyBudgetExceeded(message, budget, ct);
            return;
        }

        await greetService.SuppressAsync(message.Author.Id, GreetSuppressionReason.Invoked, ct);

        // Walk the reply chain to build multi-turn conversation history
        List<(bool IsBot, string Content)> chain = [];
        var current = botMessage as RestMessage;
        while (current is not null)
        {
            var isBot = current.Author.Id == gatewayClient.Id;
            // Bot messages use embeds; user messages use Content (minus the reply ping)
            var content = isBot
                ? current.Embeds.FirstOrDefault()?.Description ?? current.Content
                : current.Content.Replace($"<@{gatewayClient.Id}>", "").Trim();
            if (!string.IsNullOrEmpty(content))
                chain.Add((isBot, content));
            current = current.ReferencedMessage;
        }

        chain.Reverse();

        // Build proper multi-turn conversation for Claude
        List<ChatMessage> conversation = [];
        foreach (var (isBot, content) in chain)
            conversation.Add(new ChatMessage(isBot ? "assistant" : "user", content));

        // Add the current follow-up as the final user turn. Strip the bot's @mention token
        // (Discord auto-pings on reply by default) so Claude doesn't see raw <@id> noise.
        var botMention = $"<@{gatewayClient.Id}>";
        var followUpText = message.Content.Replace(botMention, "").Trim();
        conversation.Add(new ChatMessage("user", followUpText));

        var attachments = ExtractAttachments(message);
        // Reply-to-bot stays in-place: continuation of an existing conversation, no thread spawn.
        // If the bot's previous message was inside a thread, message.ChannelId already is that thread.
        await RespondWithConversation(message, message.ChannelId, conversation, attachments, followUpText, ct: ct);
    }

    private async Task HandleInvocationOnBehalf(Message message, RestMessage targetMessage, CancellationToken ct = default)
    {
        var budget = await rateLimiterService.CheckBudgetAsync(message.Author.Id, ct);
        if (!budget.Allowed)
        {
            await NotifyBudgetExceeded(message, budget, ct);
            return;
        }

        // Someone's running the bot on this user's behalf — suppress the greet for the
        // target user so they don't get a "want me to look at this?" prompt later.
        if (!targetMessage.Author.IsBot && targetMessage.Author.Id != message.Author.Id)
            await greetService.SuppressAsync(targetMessage.Author.Id, GreetSuppressionReason.Invoked, ct);

        await greetService.SuppressAsync(message.Author.Id, GreetSuppressionReason.Invoked, ct);

        // Gather context from the target user's messages, always including the replied-to message
        var (conversation, attachments, question) = await GatherUserContext(message, targetMessage.Author.Id, targetMessage, ct);

        var responseChannelId = await EnsureThreadAsync(message, ct);
        await RespondWithConversation(message, responseChannelId, conversation, attachments, question, ct: ct);
    }

    private async Task HandleDirectMention(Message message, CancellationToken ct = default)
    {
        var budget = await rateLimiterService.CheckBudgetAsync(message.Author.Id, ct);
        if (!budget.Allowed)
        {
            await NotifyBudgetExceeded(message, budget, ct);
            return;
        }

        // They've invoked the bot themselves — no need to ever offer.
        await greetService.SuppressAsync(message.Author.Id, GreetSuppressionReason.Invoked, ct);

        // Gather context from the invoking user's messages only
        var (conversation, attachments, question) = await GatherUserContext(message, message.Author.Id, ct: ct);

        // Bare @mention in a quiet channel: no text, no recent messages, no images. Claude would only
        // ask what the question is, so ask directly and skip the call and the thread.
        var mentionText = message.Content.Replace($"<@{gatewayClient.Id}>", "").Trim();
        if (mentionText.Length == 0 && conversation.Count == 1 && attachments.Count == 0)
        {
            await AskForQuestion(message, ct);
            return;
        }

        var responseChannelId = await EnsureThreadAsync(message, ct);
        await RespondWithConversation(message, responseChannelId, conversation, attachments, question, ct: ct);
    }

    private async Task<bool> IsBotThreadAsync(Message message, CancellationToken ct) =>
        await IsThreadChannelAsync(message, ct)
        && await feedbackService.HasBotRespondedInChannelAsync(message.ChannelId, ct);

    // An un-pinged message in a bot thread is a follow-up only if it isn't aimed at another
    // human, has some text or an image, and comes from someone in the conversation: a user who
    // has invoked the bot in this thread, or the person an on-behalf thread was started for.
    // Skipped messages still appear as user turns in the next request's thread history.
    private async Task<bool> IsThreadFollowUpAsync(Message message, CancellationToken ct)
    {
        var authorId = message.Author.Id;

        if (message.ReferencedMessage is { Author: { IsBot: false } repliedAuthor } && repliedAuthor.Id != authorId)
            return false;
        if (message.MentionedUsers.Any(u => !u.IsBot && u.Id != authorId))
            return false;
        if (!message.Attachments.Any() && !CustomEmojiRegex().Replace(message.Content, "").Any(char.IsLetterOrDigit))
            return false;

        if (await feedbackService.HasUserInvokedInChannelAsync(message.ChannelId, authorId, ct))
            return true;

        return await TryGetThreadStarterAsync(message, ct) is { } starter
               && (starter.Author.Id == authorId || starter.ReferencedMessage?.Author.Id == authorId);
    }

    [GeneratedRegex(@"<a?:\w+:\d+>")]
    private static partial Regex CustomEmojiRegex();

    private async Task HandleThreadConversation(Message message, bool isDirectInvocation = true, CancellationToken ct = default)
    {
        var budget = await rateLimiterService.CheckBudgetAsync(message.Author.Id, ct);
        if (!budget.Allowed)
        {
            // Only notify when the bot was addressed; a notice per chat line would flood the thread.
            if (isDirectInvocation)
                await NotifyBudgetExceeded(message, budget, ct);
            else
                LogThreadMessageSkipped(message.Id, message.Author.Id);
            return;
        }

        await greetService.SuppressAsync(message.Author.Id, GreetSuppressionReason.Invoked, ct);

        var (conversation, attachments, question) = await GatherThreadConversation(message, ct);
        await RespondWithConversation(message, message.ChannelId, conversation, attachments, question, isDirectInvocation, cacheConversation: true, ct: ct);
    }

    private const int MaxThreadHistory = 100;
    private const int MaxAttachmentsPerRequest = 5;

    // Rebuilds a bot thread as real turns: the message the thread was started from, then every
    // human message as a user turn and every bot answer as an assistant turn, oldest first.
    // Compared with the flattened context blob used for first invocations, the model sees its
    // own earlier answers as its own turns, and earlier turns come out byte-identical on every
    // follow-up, so the conversation prefix is served from the prompt cache.
    //
    // Everything here must format the same way on every request or the cache misses: names
    // skip guild nicknames (REST history has no member data, the live gateway message does),
    // and the current message is formatted exactly as it will appear in the next request.
    private async Task<(List<ChatMessage> Conversation, List<AttachmentInfo> Attachments, string Question)> GatherThreadConversation(
        Message message, CancellationToken ct)
    {
        var botUserId = gatewayClient.Id;

        List<RestMessage> history = [];
        await foreach (var m in restClient.GetMessagesAsync(message.ChannelId,
                           new PaginationProperties<ulong> { From = message.Id, Direction = PaginationDirection.Before, BatchSize = MaxThreadHistory })
                           .WithCancellation(ct))
        {
            history.Add(m);
            if (history.Count >= MaxThreadHistory)
                break;
        }
        history.Reverse();

        List<ChatMessage> conversation = [];

        // The thread's starter lives in the parent channel. If it was itself a reply (someone
        // invoking the bot on another user's message), that message is the real question.
        if (await TryGetThreadStarterAsync(message, ct) is { } starter)
        {
            if (starter.ReferencedMessage is { } repliedTo && FormatThreadUserTurn(repliedTo) is { } repliedTurn)
                conversation.Add(new ChatMessage("user", repliedTurn));
            if (FormatThreadUserTurn(starter) is { } starterTurn)
                conversation.Add(new ChatMessage("user", starterTurn));
        }

        // Attachments posted since the bot last answered haven't been seen yet; older ones were
        // covered by an earlier answer and aren't worth re-sending on every follow-up. A silent
        // off-topic skip leaves no bot turn, so it's recorded against the user's message id and
        // anything at or below the newest recorded id counts as handled.
        var handledUpTo = await feedbackService.GetLatestHandledMessageIdAsync(message.ChannelId, ct) ?? 0;
        List<AttachmentInfo> attachments = [];
        foreach (var m in history)
        {
            if (m.Type is not (MessageType.Default or MessageType.Reply))
                continue;

            if (m.Author.Id == botUserId)
            {
                if (FormatThreadBotTurn(m) is { } botTurn)
                {
                    conversation.Add(new ChatMessage("assistant", botTurn));
                    attachments.Clear();
                }
            }
            else if (!m.Author.IsBot && FormatThreadUserTurn(m) is { } userTurn)
            {
                conversation.Add(new ChatMessage("user", userTurn));
                if (m.Id > handledUpTo)
                    attachments.AddRange(ExtractAttachments(m));
            }
        }

        var question = FormatThreadUserTurn(message) ?? "(no text)";
        conversation.Add(new ChatMessage("user", question));
        attachments.AddRange(ExtractAttachments(message));

        // Keep the newest few, so a burst of uploads can't balloon a single request.
        if (attachments.Count > MaxAttachmentsPerRequest)
            attachments.RemoveRange(0, attachments.Count - MaxAttachmentsPerRequest);

        return (conversation, attachments, question);
    }

    private async Task<RestMessage?> TryGetThreadStarterAsync(Message message, CancellationToken ct)
    {
        try
        {
            var thread = message.Channel as GuildThread
                         ?? await restClient.GetChannelAsync(message.ChannelId, cancellationToken: ct) as GuildThread;
            if (thread is null)
                return null;

            // Threads spawned on a message share that message's id.
            return await restClient.GetMessageAsync(thread.ParentId, thread.Id, cancellationToken: ct);
        }
        catch
        {
            // Thread not started from a message, or the starter was deleted.
            return null;
        }
    }

    private string? FormatThreadUserTurn(RestMessage m)
    {
        var text = m.Content.Replace($"<@{gatewayClient.Id}>", "").Trim();
        var hasAttachment = m.Attachments.Any();
        if (text.Length == 0 && !hasAttachment)
            return null;

        var name = m.Author.GlobalName ?? m.Author.Username;
        return $"[{m.CreatedAt:HH:mm}] {name}: {text}{AttachmentInfo.Describe(m.Attachments)}";
    }

    // The answer embeds (untitled), plus the follow-up questions the bot asked. Resources and
    // footers are presentation, not conversation. Placeholders mean a request is in flight.
    private static string? FormatThreadBotTurn(RestMessage m)
    {
        var answer = string.Join("\n", m.Embeds
            .Where(e => e.Title is null && !string.IsNullOrWhiteSpace(e.Description))
            .Select(e => e.Description));
        if (answer.Length == 0)
            answer = m.Content;
        // Error notices aren't answers; keep them out of the model's view of its own history.
        if (string.IsNullOrWhiteSpace(answer)
            || EmbedResponseFormatter.IsPlaceholder(answer)
            || answer.StartsWith("Something went wrong", StringComparison.Ordinal))
            return null;

        if (m.Embeds.FirstOrDefault(e => e.Title == EmbedResponseFormatter.QuestionsTitle) is { Description: { } asked })
            answer += $"\n\nI asked:\n{asked}";

        return answer;
    }

    // Returns the channel id the bot should post into. If the invoking message is in a
    // regular text channel, a thread is spawned on the user's message and that thread's id
    // is returned. If already inside a thread (or a forum/voice channel where threads don't
    // apply), the original channel id is returned. Thread name is derived from the user's
    // question, truncated to fit Discord's 100-char limit.
    private async Task<ulong> EnsureThreadAsync(Message message, CancellationToken ct)
    {
        var type = await ResolveChannelTypeAsync(message, ct);

        // Already a thread, or in a channel where threads don't apply (DM, voice, forum,
        // category). Either way, post in the original channel.
        if (type is ChannelType.PublicGuildThread
                 or ChannelType.PrivateGuildThread
                 or ChannelType.AnnouncementGuildThread)
            return message.ChannelId;

        if (type is not (ChannelType.TextGuildChannel or ChannelType.AnnouncementGuildChannel or null))
            return message.ChannelId;

        try
        {
            var botMention = $"<@{gatewayClient.Id}>";
            var stripped = message.Content.Replace(botMention, "").Trim();
            // Initial name from the question — renamed once Claude returns a topic.
            var threadName = ThreadNaming.Build(stripped);
            var thread = await restClient.CreateGuildThreadAsync(
                message.ChannelId,
                message.Id,
                new GuildThreadFromMessageProperties(threadName),
                cancellationToken: ct);
            return thread.Id;
        }
        catch (Exception ex)
        {
            // If thread creation fails (permissions, archived, wrong channel type, etc.),
            // fall back to replying in the parent channel rather than dropping the question.
            LogThreadCreationFailed(ex, message.ChannelId);
            return message.ChannelId;
        }
    }

    // Question is what gets persisted as the Feedback prompt — the actual message(s) being answered,
    // not the synthetic "Answer the primary question…" turn the model sees.
    private async Task<(List<ChatMessage> Conversation, List<AttachmentInfo> Attachments, string Question)> GatherUserContext(
        Message invokingMessage, ulong contextUserId, RestMessage? anchorMessage = null, CancellationToken ct = default)
    {
        var botUserId = gatewayClient.Id;

        // Fetch recent channel messages
        var recentMessages = await restClient.GetMessagesAroundAsync(invokingMessage.ChannelId, invokingMessage.Id, 50, null, ct);
        var now = DateTimeOffset.UtcNow;

        // IDs to exclude from the time-filtered search (handled separately)
        HashSet<ulong> excludeIds = [invokingMessage.Id];
        if (anchorMessage is not null)
            excludeIds.Add(anchorMessage.Id);

        // Include all messages within 12 hours for conversation context (including bot messages)
        var channelMessages = recentMessages
            .Where(m => !excludeIds.Contains(m.Id))
            .Where(m => now - m.CreatedAt < TimeSpan.FromHours(12))
            .OrderBy(m => m.Id)
            .ToList();

        // Collect attachments from the invoking message, anchor, and context user's messages
        var attachments = ExtractAttachments(invokingMessage);
        if (anchorMessage is not null)
            attachments.AddRange(ExtractAttachments(anchorMessage));
        foreach (var m in channelMessages.Where(m => m.Author.Id == contextUserId))
            attachments.AddRange(ExtractAttachments(m));

        // Build background context string
        List<string> contextParts = [];
        var recentThreshold = TimeSpan.FromHours(2);

        // Always include the anchor message first if present (the replied-to message, regardless of age)
        if (anchorMessage is not null)
        {
            var name = GetDisplayName(anchorMessage.Author);
            var time = anchorMessage.CreatedAt.ToString("HH:mm");
            contextParts.Add($"[Primary question — this is the message the bot was invoked on]:\n[{time}] {name}: {anchorMessage.Content}{AttachmentInfo.Describe(anchorMessage.Attachments)}");
        }

        var olderMessages = channelMessages.Where(m => now - m.CreatedAt >= recentThreshold).ToList();
        var recentContextMessages = channelMessages.Where(m => now - m.CreatedAt < recentThreshold).ToList();

        if (olderMessages.Count > 0)
        {
            contextParts.Add("[Older context — for background only]");
            foreach (var m in olderMessages)
                contextParts.Add(FormatContextMessage(m, botUserId));
        }

        if (recentContextMessages.Count > 0)
        {
            contextParts.Add("[Relevant context — within the last 2 hours]");
            foreach (var m in recentContextMessages)
                contextParts.Add(FormatContextMessage(m, botUserId));
        }

        // Build the conversation as: background context (user) -> ack (model) -> current question (user)
        List<ChatMessage> conversation = [];

        if (contextParts.Count > 0)
        {
            conversation.Add(new ChatMessage("user", string.Join("\n", contextParts)));
            conversation.Add(new ChatMessage("assistant", "Understood. I've read the conversation context. What's the question?"));
        }

        // Handle the invoking message itself
        var botMention = $"<@{botUserId}>";
        var invokerText = invokingMessage.Content.Replace(botMention, "").Trim();

        List<string> questionParts = [];
        if (anchorMessage is not null && !string.IsNullOrWhiteSpace(anchorMessage.Content))
            questionParts.Add($"[{anchorMessage.CreatedAt:HH:mm}] {GetDisplayName(anchorMessage.Author)}: {anchorMessage.Content}");

        if (!string.IsNullOrWhiteSpace(invokerText))
        {
            var invokerName = GetDisplayName(invokingMessage.Author);
            var invokerTime = invokingMessage.CreatedAt.ToString("HH:mm");
            var invokerLine = $"[{invokerTime}] {invokerName}: {invokerText}";
            conversation.Add(new ChatMessage("user", invokerLine));
            questionParts.Add(invokerLine);
        }
        else if (anchorMessage is not null)
        {
            conversation.Add(new ChatMessage("user", "Answer the primary question from the context above."));
        }
        else
        {
            conversation.Add(new ChatMessage("user", "Answer based on the user's recent messages and any attached images."));
            // Bare @mention: the question is whatever the user said most recently.
            var lastUserMessage = channelMessages.LastOrDefault(m => m.Author.Id == contextUserId && !string.IsNullOrWhiteSpace(m.Content));
            if (lastUserMessage is not null)
                questionParts.Add($"[{lastUserMessage.CreatedAt:HH:mm}] {GetDisplayName(lastUserMessage.Author)}: {lastUserMessage.Content}");
        }

        var question = questionParts.Count > 0 ? string.Join("\n", questionParts) : conversation[^1].Content;
        return (conversation, attachments, question);
    }

    private string FormatContextMessage(RestMessage m, ulong botUserId)
    {
        var time = m.CreatedAt.ToString("HH:mm");
        if (m.Author.Id == botUserId)
        {
            // Bot messages store their response in embed descriptions
            var content = m.Embeds.FirstOrDefault()?.Description ?? m.Content;
            return $"[{time}] qBitBot (you): {content}";
        }
        var name = GetDisplayName(m.Author);
        return $"[{time}] {name}: {m.Content}{AttachmentInfo.Describe(m.Attachments)}";
    }

    private static string GetDisplayName(User author) =>
        (author as GuildUser)?.Nickname ?? author.GlobalName ?? author.Username;

    private async Task RespondWithConversation(Message message, ulong targetChannelId, List<ChatMessage> conversation, List<AttachmentInfo> attachments, string prompt, bool isDirectInvocation = true, bool cacheConversation = false, CancellationToken ct = default)
    {
        // Reply references only work inside the same channel as the original message.
        // When responding inside a spawned thread, the thread itself anchors the conversation.
        var sameChannel = targetChannelId == message.ChannelId;

        // Post a placeholder right away so the user sees the bot has accepted the question
        // while Claude runs. The placeholder gets edited in-place with the final response.
        // No placeholder for un-pinged follow-ups: most turn out to be chatter that gets no reply,
        // and a placeholder posted then deleted per message is a visible flash and a Discord send
        // that counts against the rate limit. The typing indicator still shows while Claude runs.
        RestMessage? placeholder = null;
        if (isDirectInvocation)
        {
            try
            {
                var placeholderProps = new MessageProperties
                {
                    Embeds = [EmbedResponseFormatter.BuildPlaceholderEmbed()]
                };
                if (sameChannel)
                    placeholderProps.MessageReference = MessageReferenceProperties.Reply(message.Id);
                placeholder = await restClient.SendMessageAsync(targetChannelId, placeholderProps, null, ct);
            }
            catch (Exception ex)
            {
                LogPlaceholderSendFailed(ex);
                // Fall through — we can still try to send the final response even without a placeholder.
            }
        }

        try
        {
            using var typing = restClient.EnterTypingScope(targetChannelId);
            var result = await claudeService.AskAsync(conversation, attachments, cacheConversation, ct);

            if (result.IsFailure || result.Value is null)
            {
                if (placeholder is not null)
                    await TryReplaceWithError(targetChannelId, placeholder.Id, ct);
                return;
            }

            var botResponse = result.Value;

            // Rejection: edit placeholder to the rejection embed, or stay silent when the bot
            // wasn't addressed directly. Persisted either way so it counts toward the daily turn
            // budget; a silent one is keyed on the user's message id, which is unique like a real
            // bot message id and marks that message's attachments as handled.
            if (!botResponse.ShouldRespond)
            {
                if (!isDirectInvocation)
                {
                    await feedbackService.RecordResponseAsync(
                        botResponse, prompt, message.Id,
                        targetChannelId, message.Author.Id, message.GuildId, ct);
                    LogSilentRejection(message.Id, message.Author.Id, botResponse.Intent);
                    return;
                }

                var rejection = botResponse.IsPiracy
                    ? "Sorry, I can't help with that. I'm only able to assist with qBitTorrent client questions — topics related to piracy or illegal downloads are outside my scope."
                    : "That doesn't seem to be a qBitTorrent question. I can help with qBitTorrent client configuration, troubleshooting, and usage — feel free to ask!";
                var rejectionEmbed = new EmbedProperties
                {
                    Description = rejection,
                    Color = new Color(158, 158, 158),
                    Footer = EmbedResponseFormatter.Footer
                };

                ulong rejectionMessageId;
                if (placeholder is not null)
                {
                    await restClient.ModifyMessageAsync(targetChannelId, placeholder.Id, opts =>
                    {
                        opts.Embeds = [rejectionEmbed];
                        opts.Components = [];
                    }, null, ct);
                    rejectionMessageId = placeholder.Id;
                }
                else
                {
                    var rejectionProps = new MessageProperties { Embeds = [rejectionEmbed] };
                    if (sameChannel)
                        rejectionProps.MessageReference = MessageReferenceProperties.Reply(message.Id);
                    var rejectionMsg = await restClient.SendMessageAsync(targetChannelId, rejectionProps, null, ct);
                    rejectionMessageId = rejectionMsg.Id;
                }

                await feedbackService.RecordResponseAsync(
                    botResponse, prompt, rejectionMessageId,
                    targetChannelId, message.Author.Id, message.GuildId, ct);
                return;
            }

            // On-topic: assemble [answer..., questions?, resources?] embeds and post as a
            // single message. Buttons attach to the message; the message id is persisted so
            // FeedbackButtonHandler / Why can look it up.
            var embeds = EmbedResponseFormatter.BuildEmbeds(botResponse);
            ulong feedbackMessageId;

            if (placeholder is not null)
            {
                await restClient.ModifyMessageAsync(targetChannelId, placeholder.Id, opts =>
                {
                    opts.Embeds = embeds;
                    opts.Components = [EmbedResponseFormatter.FeedbackButtons];
                }, null, ct);
                feedbackMessageId = placeholder.Id;
            }
            else
            {
                var props = new MessageProperties
                {
                    Embeds = embeds,
                    Components = [EmbedResponseFormatter.FeedbackButtons]
                };
                if (sameChannel)
                    props.MessageReference = MessageReferenceProperties.Reply(message.Id);
                var sent = await restClient.SendMessageAsync(targetChannelId, props, null, ct);
                feedbackMessageId = sent.Id;
            }

            await feedbackService.RecordResponseAsync(
                botResponse,
                prompt,
                feedbackMessageId,
                targetChannelId,
                message.Author.Id,
                message.GuildId,
                ct);

            // If we spawned a thread (targetChannelId differs from invoking channel) rename it
            // to Claude's chosen topic for searchability. Best-effort; failure ignored.
            if (!sameChannel && !string.IsNullOrWhiteSpace(botResponse.Topic))
                await ThreadNaming.TryRenameAsync(restClient, targetChannelId, ThreadNaming.Build(botResponse.Topic), ct);
        }
        catch (Exception ex)
        {
            LogResponseFailed(ex, message.Id, message.Author.Id);
            if (placeholder is not null)
                await TryReplaceWithError(targetChannelId, placeholder.Id, ct);
            else
                await SendErrorReply(message.ChannelId, message.Id, "direct invocation", ex, ct);
        }
    }

    private async Task TryReplaceWithError(ulong channelId, ulong messageId, CancellationToken ct)
    {
        try
        {
            var contact = botConfig.Value.ErrorContactHandle;
            await restClient.ModifyMessageAsync(channelId, messageId, opts =>
            {
                opts.Embeds = [new EmbedProperties
                {
                    Description = $"Something went wrong while processing your request. Please ping {contact} if this keeps happening.",
                    Color = new Color(229, 57, 53)
                }];
                opts.Components = [];
            }, null, ct);
        }
        catch (Exception ex)
        {
            LogErrorReplyFailed(ex);
        }
    }

    private async Task TryDeletePlaceholder(ulong channelId, ulong messageId, CancellationToken ct)
    {
        try
        {
            await restClient.DeleteMessageAsync(channelId, messageId, null, ct);
        }
        catch (Exception ex)
        {
            LogPlaceholderDeleteFailed(ex);
        }
    }

    private static bool IsBotMentioned(Message message, ulong botUserId) =>
        message.MentionedUsers.Any(u => u.Id == botUserId);

    private static List<AttachmentInfo> ExtractAttachments(RestMessage message) =>
        AttachmentInfo.FromAll(message.Attachments);

    private async Task NotifyBudgetExceeded(Message message, BudgetCheck budget, CancellationToken ct = default)
    {
        if (!rateLimiterService.TryClaimBudgetNotice(message.Author.Id, budget.ResetAt))
        {
            LogBudgetNoticeSuppressed(message.Author.Id);
            return;
        }

        try
        {
            var resetIn = budget.ResetAt.HasValue
                ? budget.ResetAt.Value - DateTimeOffset.UtcNow
                : TimeSpan.Zero;
            var resetStr = resetIn >= TimeSpan.FromHours(1)
                ? $"{(int)resetIn.TotalHours}h {resetIn.Minutes}m"
                : $"{Math.Max(1, (int)resetIn.TotalMinutes)}m";

            await restClient.SendMessageAsync(message.ChannelId, new MessageProperties
            {
                Content = $"You've used **{budget.Used}/{budget.Limit}** qBitBot requests in the last 24 hours. "
                        + $"Your next slot opens in **{resetStr}**.\n"
                        + "For longer discussions, try [Gemini](<https://gemini.google.com/>) or [Claude](<https://claude.ai/>) directly.",
                MessageReference = MessageReferenceProperties.Reply(message.Id)
            }, null, ct);
        }
        catch (Exception ex)
        {
            LogBudgetNotificationFailed(ex);
        }
    }

    private async Task AskForQuestion(Message message, CancellationToken ct = default)
    {
        try
        {
            await restClient.SendMessageAsync(message.ChannelId, new MessageProperties
            {
                Content = "What do you need help with? @mention me again with your qBittorrent question in the same message, "
                        + "or reply to the message you want me to look at.",
                MessageReference = MessageReferenceProperties.Reply(message.Id)
            }, null, ct);
        }
        catch (Exception ex)
        {
            LogAskForQuestionFailed(ex);
        }
    }

    private async Task SendErrorReply(ulong channelId, ulong replyToMessageId, string context, Exception ex, CancellationToken ct = default)
    {
        try
        {
            var topFrame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "unknown";
            var errorInfo = $"`{ex.GetType().Name}: {topFrame}`";
            var contact = botConfig.Value.ErrorContactHandle;

            await restClient.SendMessageAsync(channelId, new MessageProperties
            {
                Content = $"Something went wrong while processing your request ({context}). Please ping {contact} if this keeps happening.\n-# {errorInfo}",
                MessageReference = MessageReferenceProperties.Reply(replyToMessageId)
            }, null, ct);
        }
        catch (Exception replyEx)
        {
            LogErrorReplyFailed(replyEx);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Bot thread message {MessageId} from user {UserId} isn't addressed to the bot — skipped")]
    private partial void LogThreadMessageSkipped(ulong messageId, ulong userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Un-pinged thread message {MessageId} from user {UserId} classified {Intent} — no reply posted")]
    private partial void LogSilentRejection(ulong messageId, ulong userId, string intent);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to respond to message {MessageId} from user {UserId}")]
    private partial void LogResponseFailed(Exception ex, ulong messageId, ulong userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to send budget-exceeded notification")]
    private partial void LogBudgetNotificationFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Budget notice already sent to {UserId}; ignoring ping")]
    private partial void LogBudgetNoticeSuppressed(ulong userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to ask for a question after a bare mention")]
    private partial void LogAskForQuestionFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to create thread in channel {ChannelId} — falling back to in-channel reply")]
    private partial void LogThreadCreationFailed(Exception ex, ulong channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to send placeholder message")]
    private partial void LogPlaceholderSendFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to delete placeholder after off-topic / non-direct invocation")]
    private partial void LogPlaceholderDeleteFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to send error reply")]
    private partial void LogErrorReplyFailed(Exception ex);
}
