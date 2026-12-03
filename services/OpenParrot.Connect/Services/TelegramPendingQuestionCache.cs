using System.Collections.Concurrent;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

/// <summary>
/// Connect-side mirror of a pending <c>user_question</c>. The Route registry is
/// the source of truth for blocking the run; this cache is the source of truth
/// for translating a Telegram <c>callback_query</c> or follow-up text message
/// into the right <c>questionId → answer</c> pair to POST back to Route.
/// </summary>
public sealed record PendingTelegramQuestion(
    string QuestionId,
    string RunId,
    string AgentId,
    long ChatId,
    long MessageId,
    IReadOnlyList<QuestionDescriptor> Questions,
    // Toggle state for multi-select: HashSet of "{qIndex}:{oIndex}".
    HashSet<string> Selected,
    // Index of the question currently waiting for a free-text answer, or null.
    int? AwaitingFreeTextForIndex,
    DateTimeOffset ExpiresAt);

public interface ITelegramPendingQuestionCache
{
    void Put(PendingTelegramQuestion question);
    PendingTelegramQuestion? GetByQuestionId(string questionId);
    PendingTelegramQuestion? ConsumeByAwaitingFreeText(long chatId);
    void Remove(string questionId);
}

public sealed class TelegramPendingQuestionCache(
    ILogger<TelegramPendingQuestionCache> logger) : ITelegramPendingQuestionCache
{
    private readonly ConcurrentDictionary<string, PendingTelegramQuestion> _byQuestionId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, string> _chatAwaitingFreeText = new();

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(11);

    public void Put(PendingTelegramQuestion question)
    {
        _byQuestionId[question.QuestionId] = question;
        Sweep();
    }

    public PendingTelegramQuestion? GetByQuestionId(string questionId)
    {
        Sweep();
        return _byQuestionId.TryGetValue(questionId, out var found) ? found : null;
    }

    public PendingTelegramQuestion? ConsumeByAwaitingFreeText(long chatId)
    {
        Sweep();
        if (_chatAwaitingFreeText.TryRemove(chatId, out var questionId))
        {
            return GetByQuestionId(questionId);
        }
        return null;
    }

    public void Remove(string questionId)
    {
        if (_byQuestionId.TryRemove(questionId, out var removed))
        {
            if (removed.AwaitingFreeTextForIndex is not null)
            {
                _chatAwaitingFreeText.TryRemove(removed.ChatId, out _);
            }
        }
    }

    public void MarkAwaitingFreeText(PendingTelegramQuestion question, int questionIndex)
    {
        var updated = question with { AwaitingFreeTextForIndex = questionIndex };
        _byQuestionId[question.QuestionId] = updated;
        _chatAwaitingFreeText[question.ChatId] = question.QuestionId;
    }

    public void ToggleSelection(PendingTelegramQuestion question, int questionIndex, int optionIndex)
    {
        var key = $"{questionIndex}:{optionIndex}";
        var selections = new HashSet<string>(question.Selected);
        if (!selections.Add(key))
        {
            selections.Remove(key);
        }
        var updated = question with { Selected = selections };
        _byQuestionId[question.QuestionId] = updated;
    }

    public IReadOnlyList<string> BuildFinalSelections(PendingTelegramQuestion question, int questionIndex)
    {
        return question.Selected
            .Where(s => s.StartsWith($"{questionIndex}:", StringComparison.Ordinal))
            .OrderBy(s => s, StringComparer.Ordinal)
            .Select(s =>
            {
                var parts = s.Split(':', 2);
                if (parts.Length != 2 || !int.TryParse(parts[1], out var optionIndex))
                {
                    return (string?)null;
                }
                if (questionIndex < 0 || questionIndex >= question.Questions.Count)
                {
                    return null;
                }
                var q = question.Questions[questionIndex];
                if (q.Options is null || optionIndex < 0 || optionIndex >= q.Options.Count)
                {
                    return null;
                }
                return q.Options[optionIndex].Label;
            })
            .Where(label => label is not null)
            .Cast<string>()
            .ToArray();
    }

    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _byQuestionId)
        {
            if (pair.Value.ExpiresAt < now)
            {
                if (_byQuestionId.TryRemove(pair.Key, out var removed))
                {
                    if (removed.AwaitingFreeTextForIndex is not null)
                    {
                        _chatAwaitingFreeText.TryRemove(removed.ChatId, out _);
                    }
                    logger.LogDebug(
                        "TelegramPendingQuestionCache swept expired question {QuestionId} for agent {AgentId}.",
                        removed.QuestionId, removed.AgentId);
                }
            }
        }
    }
}
