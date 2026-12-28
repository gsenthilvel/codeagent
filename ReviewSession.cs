using Microsoft.Extensions.AI;

namespace CodeAgent;

/// <summary>
/// Multi-turn conversation with the tool-calling chat client.
/// </summary>
public sealed class ReviewSession
{
    private const int MaxEditContinuations = 2;

    private readonly IChatClient _client;
    private readonly ChatOptions _options;
    private readonly TurnActivity _activity;
    private readonly List<ChatMessage> _messages;

    public ReviewSession(IChatClient client, ChatOptions options, string workspace, TurnActivity activity)
    {
        _client = client;
        _options = options;
        _activity = activity;
        _messages = [new(ChatRole.System, BuildSystemPrompt(workspace))];
    }

    public static string BuildSystemPrompt(string workspace) =>
        $"""
        You are a code review and editing agent. The workspace root is {workspace}.
        Paths you pass to tools are relative to that root.

        Tools:
        - ListFiles sees the tree. Use it before assuming a file exists.
        - ReadFile returns lines as N|text. The N| prefix is not part of the file.
        - Search finds a literal string.
        - ReplaceInFile writes a sibling copy and does not modify the original. samples/BuggyCalculator.cs stays as it is; the edit is saved as samples/BuggyCalculator.fixed.cs in the same folder. Pass the original path. oldText must be copied exactly, without N| prefixes, and must match once.
        - WriteFile creates or overwrites that same .fixed sibling. Prefer ReplaceInFile for existing files.
        - Build compiles the whole workspace. It takes no file path. Call it once, after every requested edit is done.

        How to work:
        - Inspect the code with the tools before you review it. Do not invent file contents or line numbers.
        - When reviewing, cite path and line number, order findings by severity, and explain the impact of each one.
        - Edit only when the user asks you to change code. When they ask to fix several bugs, call ReplaceInFile for every fix before you summarize. Do not end with a promise to edit. After each edit, read the .fixed file, not the original.
        - A build result that only says the running CodeAgent executable is locked is not a code error. Do not tell the user to stop the process, clean bin or obj, or change permissions. Summarize the code changes.
        - If a tool returns an error, adjust the arguments and try again. Do not claim a change succeeded unless the tool result says so.
        - Stay inside the workspace.
        """;

    public void Reset()
    {
        var system = _messages[0];
        _messages.Clear();
        _messages.Add(system);
    }

    public async Task RunTurnAsync(string userText, CancellationToken cancellationToken)
    {
        _messages.Add(new ChatMessage(ChatRole.User, userText));
        var wantsEdits = WantsEdits(userText);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                _activity.Reset();
                Console.Error.WriteLine("[agent] waiting for the model...");
                List<ChatResponseUpdate> updates = [];
                var wroteText = false;
                await foreach (var update in _client.GetStreamingResponseAsync(
                    _messages, OptionsFor(attempt, wantsEdits), cancellationToken))
                {
                    updates.Add(update);
                    if (string.IsNullOrEmpty(update.Text))
                        continue;

                    if (!wroteText)
                    {
                        Console.WriteLine();
                        wroteText = true;
                    }

                    Console.Write(update.Text);
                }

                var response = updates.ToChatResponse();
                _messages.AddMessages(response);
                if (!wroteText)
                {
                    Console.WriteLine();
                    Console.WriteLine(VisibleText(response));
                }

                Console.WriteLine();

                if (!wantsEdits || _activity.Edited || attempt >= MaxEditContinuations)
                    return;

                Console.Error.WriteLine("[agent] No file was changed. Asking the model to apply the edits.");
                _messages.Add(new ChatMessage(ChatRole.User, """
                    You have not modified any file. Call ReplaceInFile for each remaining bug now.
                    Do not describe the plan again. A prose answer does not change the code.
                    """));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RemoveTrailingUserMessage();
            Console.Error.WriteLine("Turn cancelled. No further edits were made.");
        }
        catch (OperationCanceledException ex)
        {
            RemoveTrailingUserMessage();
            Console.Error.WriteLine($"The model request timed out before it finished: {ex.Message}");
        }
        catch (Exception ex)
        {
            RemoveTrailingUserMessage();
            Console.Error.WriteLine($"Request failed: {ex.Message}");
            if (IsConnectionRefused(ex))
            {
                Console.Error.WriteLine(
                    "Ollama is not accepting connections. Start it, then pull a tool-capable model: ollama pull qwen3:8b");
            }
        }
    }

    public async Task RunInteractiveAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine("Enter a request. /reset clears the conversation, /help lists commands, /exit quits.");
        Console.WriteLine();

        while (!cancellationToken.IsCancellationRequested)
        {
            Console.Write("> ");
            var line = Console.ReadLine();
            if (line is null)
                break;

            line = line.Trim();
            if (line.Length == 0)
                continue;

            switch (line)
            {
                case "/exit" or "/quit":
                    return;
                case "/reset":
                    Reset();
                    Console.WriteLine("Conversation cleared.");
                    continue;
                case "/help":
                    Console.WriteLine("Ask for a review or an edit, for example: review samples/BuggyCalculator.cs and fix the bugs.");
                    Console.WriteLine("/reset  clear conversation history");
                    Console.WriteLine("/exit   quit");
                    continue;
            }

            await RunTurnAsync(line, cancellationToken);
        }
    }

    private ChatOptions OptionsFor(int attempt, bool wantsEdits)
    {
        if (attempt == 0 || !wantsEdits)
            return _options;

        return new ChatOptions
        {
            Temperature = _options.Temperature,
            Reasoning = _options.Reasoning,
            Tools = _options.Tools,
            ToolMode = ChatToolMode.RequireAny,
        };
    }

    private static bool WantsEdits(string userText) =>
        userText.Contains("fix", StringComparison.OrdinalIgnoreCase)
        || userText.Contains("edit", StringComparison.OrdinalIgnoreCase)
        || userText.Contains("change", StringComparison.OrdinalIgnoreCase)
        || userText.Contains("correct", StringComparison.OrdinalIgnoreCase)
        || userText.Contains("repair", StringComparison.OrdinalIgnoreCase)
        || userText.Contains("patch", StringComparison.OrdinalIgnoreCase);

    private static string VisibleText(ChatResponse response)
    {
        if (!string.IsNullOrWhiteSpace(response.Text))
            return response.Text;

        var reasoning = string.Concat(response.Messages
            .SelectMany(message => message.Contents)
            .OfType<TextReasoningContent>()
            .Select(content => content.Text));

        return string.IsNullOrWhiteSpace(reasoning)
            ? "(The model returned no text.)"
            : reasoning.Trim();
    }

    private void RemoveTrailingUserMessage()
    {
        if (_messages.Count > 1 && _messages[^1].Role == ChatRole.User)
            _messages.RemoveAt(_messages.Count - 1);
    }

    private static bool IsConnectionRefused(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or System.Net.Sockets.SocketException)
                return true;
        }

        return ex.Message.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("connection", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Tools invoked during the current model call.
/// </summary>
public sealed class TurnActivity
{
    private readonly List<string> _tools = [];

    public bool Edited => _tools.Exists(name =>
        name.Contains("Replace", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Write", StringComparison.OrdinalIgnoreCase));

    public void Record(string name) => _tools.Add(name);

    public void Reset() => _tools.Clear();
}
