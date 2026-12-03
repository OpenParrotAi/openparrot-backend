using System.Text;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Builds the synthetic user message that resumes a run suspended on a
/// <c>user_question</c>. The message deliberately restates the full questions
/// and answers so the continuation works even when the original chat history
/// has been pruned by retention or trimmed by the history limit.
/// </summary>
public static class UserQuestionContinuationMessageBuilder
{
    public static string BuildAnswered(
        PendingQuestionRecord record,
        IReadOnlyList<UserQuestionAnswer> answers,
        string? originalWork = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Continue the original task using the user's answers. Do not ask the same questions again.");
        AppendOriginalWork(builder, originalWork);
        AppendQuestions(builder, record, answers);
        return RoutePromptEnvelope.Wrap(RoutePromptKind.QuestionAnswered, builder.ToString());
    }

    public static string BuildDismissed(PendingQuestionRecord record, string? originalWork = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("The user skipped these questions. Continue the original task with reasonable assumptions, state material assumptions, and do not ask the same questions again.");
        AppendOriginalWork(builder, originalWork);
        AppendQuestions(builder, record, answers: null);
        return RoutePromptEnvelope.Wrap(RoutePromptKind.QuestionSkipped, builder.ToString());
    }

    private static void AppendOriginalWork(StringBuilder builder, string? originalWork)
    {
        if (string.IsNullOrWhiteSpace(originalWork))
        {
            builder.AppendLine();
            return;
        }

        builder.AppendLine();
        builder.AppendLine("## Original work");
        builder.AppendLine(originalWork);
        builder.AppendLine();
    }

    private static void AppendQuestions(StringBuilder builder, PendingQuestionRecord record, IReadOnlyList<UserQuestionAnswer>? answers)
    {
        builder.AppendLine("## Questions and resolutions");
        for (var i = 0; i < record.Questions.Count; i++)
        {
            var question = record.Questions[i];
            builder.Append(i + 1).Append(". ");
            if (!string.IsNullOrWhiteSpace(question.Header))
            {
                builder.Append(question.Header).Append(": ");
            }
            builder.AppendLine(question.Question);

            var answer = answers?.FirstOrDefault(x => string.Equals(x.Header, question.Header, StringComparison.Ordinal))
                ?? (answers is not null && i < answers.Count ? answers[i] : null);
            if (answer is null)
            {
                builder.AppendLine("   Answer: (skipped)");
                continue;
            }

            var parts = new List<string>();
            if (answer.SelectedLabels.Count > 0)
            {
                parts.Add(string.Join(", ", answer.SelectedLabels));
            }
            if (!string.IsNullOrWhiteSpace(answer.CustomText))
            {
                parts.Add(answer.CustomText);
            }
            builder.Append("   Answer: ").AppendLine(parts.Count > 0 ? string.Join(" — ", parts) : "(no selection)");
        }
    }
}
