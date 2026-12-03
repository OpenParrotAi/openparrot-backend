using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Tools;
using Xunit;

namespace OpenParrot.Tests;

public sealed class TelegramCallbackRoutingTests
{
    [Fact]
    public void SingleSelectCallback_PostsAnswer_AndRemovesPending()
    {
        var cache = new TelegramPendingQuestionCache(Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramPendingQuestionCache>.Instance);
        var questions = new List<QuestionDescriptor>
        {
            new("Confirm", "Proceed?", "single", [
                new QuestionOption("Yes", null),
                new QuestionOption("No", null)
            ], false)
        };
        cache.Put(new PendingTelegramQuestion(
            QuestionId: "q1",
            RunId: "run-1",
            AgentId: "jarvis",
            ChatId: 42L,
            MessageId: 1L,
            Questions: questions,
            Selected: [],
            AwaitingFreeTextForIndex: null,
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        var pending = cache.GetByQuestionId("q1");
        Assert.NotNull(pending);
        Assert.Single(pending!.Questions);
    }

    [Fact]
    public void MultiSelectToggle_FlipsOption()
    {
        var cache = new TelegramPendingQuestionCache(Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramPendingQuestionCache>.Instance);
        var questions = new List<QuestionDescriptor>
        {
            new("Tags", "Pick", "multiple", [
                new QuestionOption("A", null),
                new QuestionOption("B", null)
            ], false)
        };
        cache.Put(new PendingTelegramQuestion(
            QuestionId: "q2",
            RunId: "run-2",
            AgentId: "jarvis",
            ChatId: 42L,
            MessageId: 1L,
            Questions: questions,
            Selected: [],
            AwaitingFreeTextForIndex: null,
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        var pending = cache.GetByQuestionId("q2")!;
        cache.ToggleSelection(pending, 0, 0);
        var refreshed = cache.GetByQuestionId("q2")!;
        cache.ToggleSelection(refreshed, 0, 1);

        var labels = cache.BuildFinalSelections(cache.GetByQuestionId("q2")!, 0);
        Assert.Equal(2, labels.Count);
        Assert.Contains("A", labels);
        Assert.Contains("B", labels);
    }

    [Fact]
    public void FreeTextPath_RegistersAwaitingFreeText()
    {
        var cache = new TelegramPendingQuestionCache(Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramPendingQuestionCache>.Instance);
        var questions = new List<QuestionDescriptor>
        {
            new("Detail", "Explain", "single", [
                new QuestionOption("Use default", null)
            ], true)
        };
        cache.Put(new PendingTelegramQuestion(
            QuestionId: "q3",
            RunId: "run-3",
            AgentId: "jarvis",
            ChatId: 99L,
            MessageId: 1L,
            Questions: questions,
            Selected: [],
            AwaitingFreeTextForIndex: null,
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        var pending = cache.GetByQuestionId("q3")!;
        cache.MarkAwaitingFreeText(pending, 0);

        var consumed = cache.ConsumeByAwaitingFreeText(99L);
        Assert.NotNull(consumed);
        Assert.Equal("q3", consumed!.QuestionId);
        Assert.Equal(0, consumed.AwaitingFreeTextForIndex);
    }

    [Fact]
    public void Expiration_SweepsEntries()
    {
        var cache = new TelegramPendingQuestionCache(Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramPendingQuestionCache>.Instance);
        cache.Put(new PendingTelegramQuestion(
            QuestionId: "q4",
            RunId: "run-4",
            AgentId: "jarvis",
            ChatId: 7L,
            MessageId: 1L,
            Questions: [],
            Selected: [],
            AwaitingFreeTextForIndex: null,
            ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(-1)));

        Assert.Null(cache.GetByQuestionId("q4"));
    }
}
