using Microsoft.EntityFrameworkCore;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed partial class SessionStore
{
    public async Task<ChatSessionRecord> GetProjectChatAsync(string user, string chatId, CancellationToken ct)
    {
        var chat = await dbContext.ChatSessions.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user && x.ChatSessionId == chatId, ct)
            ?? throw new BadHttpRequestException("Chat not found.", 404);
        return ToChat(chat);
    }
    public async Task<IReadOnlyList<ChatSessionRecord>> ProjectChatsAsync(string user, string project, CancellationToken ct) =>
        (await dbContext.ChatSessions.AsNoTracking().Where(x => x.UserId == user && x.ProjectId == project && x.Channel == (int)ChannelKind.App)
            .OrderByDescending(x => x.LastActivityAt).Take(1000).ToListAsync(ct)).Select(ToChat).ToArray();
    public async Task<ChatSessionRecord> AssignProjectAsync(string user, string agent, string chatId, string? project, CancellationToken ct)
    {
        if (project is not null && !Guid.TryParseExact(project, "N", out _)) throw new BadHttpRequestException("Invalid project ID.");
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        await LockChatNavigationAsync(agent, user, ct);
        var chat = await LockChatAsync(chatId, ct);
        if (chat.UserId != user || chat.AgentId != agent || chat.Channel != (int)ChannelKind.App) throw new BadHttpRequestException("Chat not found.", 404);
        if (await dbContext.Runs.AnyAsync(x => x.ChatSessionId == chatId && !TerminalRunStatuses.Contains(x.Status), ct)
            || await dbContext.PendingQuestions.AnyAsync(x => x.ChatSessionId == chatId && x.State == (int)PendingQuestionState.Pending, ct)
            || await dbContext.SessionHistoryCompressionOperations.AnyAsync(x => x.ChatSessionId == chatId && (x.Status == 0 || x.Status == 1), ct))
            throw new BadHttpRequestException("Wait until this chat is idle.", 409);
        if (chat.ProjectId != project)
        {
            await NavigationMembershipChangedAsync(agent, user, chat.ProjectId, null, ct);
            await NavigationMembershipChangedAsync(agent, user, project, chat, ct);
        }
        chat.ProjectId = project;
        await dbContext.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return ToChat(chat);
    }
}
