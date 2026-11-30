using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class ConversationTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    [Fact(Explicit = true)]
    public async Task A_question_asked_from_the_palette_fills_the_new_conversation_once()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        await LoginAsync(Page);
        await Page.GotoAsync("/settings/workspace");
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Search or jump to") }).First.ClickAsync();
        await Page.GetByRole(AriaRole.Combobox, new() { Name = "Search or jump to", Exact = true }).FillAsync("How are members admitted?");
        await Page.Keyboard.PressAsync("Shift+Enter");
        await Expect(Page).ToHaveURLAsync(Url("/"));
        var message = Page.GetByLabel("Message", new() { Exact = true });
        await Expect(message).ToHaveValueAsync("How are members admitted?");

        // The question is taken once: after the draft is cleared, going back to the page or reloading it does not bring it back.
        await message.FillAsync("");
        await Page.GotoAsync("/settings/workspace");
        await Page.GoBackAsync();
        await Expect(Page).ToHaveURLAsync(Url("/"));
        await Expect(message).ToHaveValueAsync("");
        await Page.ReloadAsync();
        await Expect(message).ToHaveValueAsync("");
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task Scrolling_to_the_end_of_a_thread_moves_it_only_by_the_scrolled_distance()
    {
        // A finished thread taller than the view, served in place of the Web API's thread and its files.
        var conversationId = Guid.NewGuid().ToString();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
        var answer = string.Join("\n\n", Enumerable.Range(1, 60).Select(n => $"Paragraph {n} of the answer, long enough to wrap onto a second line in the thread's column."));
        var thread = JsonSerializer.Serialize(new
        {
            conversation = new { conversationId, title = "A long answer", createdAt = at, lastActivityAt = at, running = false, revision = "1", source = "Web" },
            messages = new[]
            {
                new
                {
                    messageId = Guid.NewGuid().ToString(), clientMessageId = Guid.NewGuid().ToString(), ordinal = "1", text = "Explain it at length", createdAt = at,
                    profileId = Guid.NewGuid().ToString(), profileVersion = "1", sources = new { mode = "all", repositories = Array.Empty<object>(), savedContexts = Array.Empty<object>() },
                    contextReferences = Array.Empty<object>(),
                    runs = new[]
                    {
                        new
                        {
                            runId = Guid.NewGuid().ToString(), createdAt = at, completedAt = at, status = "terminal", outcome = "completed", lastEventSequence = "1", answer,
                            evidence = Array.Empty<object>(), tools = Array.Empty<object>(), steps = Array.Empty<object>(), profileId = Guid.NewGuid().ToString(),
                            artifacts = Array.Empty<object>(),
                        },
                    },
                },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await Page.RouteAsync($"**/web-api/ai/conversations/{conversationId}**", route => route.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = new Uri(route.Request.Url).AbsolutePath.EndsWith("/files", StringComparison.Ordinal) ? """{"files":[]}""" : thread,
        }));
        await Page.SetViewportSizeAsync(1440, 900);
        await LoginAsync(Page);
        await Page.GotoAsync($"/threads/{conversationId}");
        var note = Page.GetByText("AI-generated content. Check the cited sources.", new() { Exact = true });
        await Expect(note).ToBeAttachedAsync();

        // From 300 px above the end, every wheel step of 10 px moves the thread by 10 px, also within the distance where it follows new output.
        await note.EvaluateAsync("""
            note => {
                let element = note.parentElement;
                while (getComputedStyle(element).overflowY !== 'auto') element = element.parentElement;
                window.threadScroller = element;
                element.scrollTop = element.scrollHeight - element.clientHeight - 300;
            }
            """);
        await Page.Mouse.MoveAsync(720, 400);
        const string settled = "() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(Math.round(threadScroller.scrollTop)))))";
        var position = await Page.EvaluateAsync<int>(settled);
        for (var step = 0; step < 30; step++)
        {
            await Page.Mouse.WheelAsync(0, 10);
            var end = await Page.EvaluateAsync<int>("() => Math.round(threadScroller.scrollHeight - threadScroller.clientHeight)");
            var expected = Math.Min(position + 10, end);
            // The step is applied in a later frame; two frames after it, a thread that scrolls itself has moved further.
            await Page.WaitForFunctionAsync($"() => Math.round(threadScroller.scrollTop) !== {position}", null, new() { Timeout = 5_000 });
            position = await Page.EvaluateAsync<int>(settled);
            Assert.Equal(expected, position);
        }
    }
}
