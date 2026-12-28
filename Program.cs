/*
*
* This program is a code review and editing agent that uses the OllamaSharp library to interact with the Ollama API.
* It uses the Microsoft.Extensions.AI library to build the chat client and the OllamaApiClient to interact with the Ollama API.
* It uses the WorkspaceTools class to interact with the workspace and the TurnActivity class to track the activity of the agent.
* It uses the ReviewSession class to run the chat client and the ReviewSession class to run the interactive prompt.
* It uses the AgentOptions class to parse the command line arguments.
* It uses the Program class to run the program.
* The agent is able to review the code in the workspace and edit the code in the workspace.
* The agent is able to use the tools to interact with the workspace.
* 
* crafted by Ganesan Senthilvel on 27/12/2026 using Ollama and qwen3:8b model.
*/
using CodeAgent;
using Microsoft.Extensions.AI;
using OllamaSharp;

var options = AgentOptions.Parse(args);
if (options.ShowHelp)
{
    AgentOptions.PrintHelp();
    return;
}

var workspace = new WorkspaceTools(options.Workspace);
var activity = new TurnActivity();
// The default HttpClient limit is 100 seconds. qwen3:8b often takes longer between tools.
var http = new HttpClient
{
    BaseAddress = new Uri(options.Endpoint),
    Timeout = Timeout.InfiniteTimeSpan,
};
IChatClient client = new ChatClientBuilder(
        new OllamaApiClient(http, options.Model))
    .UseFunctionInvocation(configure: invoking =>
    {
        invoking.MaximumIterationsPerRequest = options.MaxIterations;
        invoking.MaximumConsecutiveErrorsPerRequest = 3;
        invoking.IncludeDetailedErrors = true;
        invoking.FunctionInvoker = async (context, cancellationToken) =>
        {
            activity.Record(context.Function.Name);
            Console.Error.WriteLine($"[tool] {context.Function.Name}({FormatArguments(context.Arguments)})");
            var result = await context.Function.InvokeAsync(context.Arguments, cancellationToken);
            Console.Error.WriteLine($"[tool] {context.Function.Name} -> {OneLine(result)}");
            return result;
        };
    })
    .Build();

ChatOptions chatOptions = new()
{
    Temperature = 0.2f,
    // qwen3 thinks by default and then returns an empty answer after the first tool call.
    Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None },
    Tools =
    [
        AIFunctionFactory.Create(workspace.ListFiles),
        AIFunctionFactory.Create(workspace.ReadFile),
        AIFunctionFactory.Create(workspace.Search),
        AIFunctionFactory.Create(workspace.ReplaceInFile),
        AIFunctionFactory.Create(workspace.WriteFile),
        AIFunctionFactory.Create(workspace.BuildAsync),
    ]
};

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

Console.WriteLine($"Code review agent  model={options.Model}  endpoint={options.Endpoint}");
Console.WriteLine($"Workspace: {workspace.Root}");

var session = new ReviewSession(client, chatOptions, workspace.Root, activity);
if (!string.IsNullOrWhiteSpace(options.Prompt))
{
    await session.RunTurnAsync(options.Prompt, cancellation.Token);
    return;
}

await session.RunInteractiveAsync(cancellation.Token);

static string FormatArguments(AIFunctionArguments arguments)
{
    if (arguments.Count == 0)
        return "";

    var parts = new List<string>(arguments.Count);
    foreach (var (name, value) in arguments)
    {
        var text = value?.ToString() ?? "";
        text = text.ReplaceLineEndings(" ");
        if (text.Length > 80)
            text = text[..80] + "...";
        parts.Add($"{name}=\"{text}\"");
    }

    return string.Join(", ", parts);
}

static string OneLine(object? result)
{
    var text = result?.ToString() ?? "";
    text = text.ReplaceLineEndings(" ").Trim();
    return text.Length <= 140 ? text : text[..140] + "...";
}

internal sealed record AgentOptions(
    string Workspace,
    string Endpoint,
    string Model,
    int MaxIterations,
    string? Prompt,
    bool ShowHelp)
{
    public static AgentOptions Parse(string[] args)
    {
        var workspace = Directory.GetCurrentDirectory();
        var endpoint = Environment.GetEnvironmentVariable("OLLAMA_ENDPOINT") ?? "http://localhost:11434";
        var model = Environment.GetEnvironmentVariable("OLLAMA_MODEL") ?? "qwen3:8b";
        var maxIterations = 24;
        string? prompt = null;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help" or "/?":
                    showHelp = true;
                    break;
                case "--workspace" or "-w":
                    workspace = Next(args, ref i, arg);
                    break;
                case "--endpoint" or "-e":
                    endpoint = Next(args, ref i, arg);
                    break;
                case "--model" or "-m":
                    model = Next(args, ref i, arg);
                    break;
                case "--max-iterations":
                    maxIterations = int.Parse(Next(args, ref i, arg));
                    break;
                case "--prompt" or "-p":
                    prompt = Next(args, ref i, arg);
                    break;
                default:
                    if (arg.StartsWith('-'))
                        throw new ArgumentException($"Unknown option {arg}. Use --help.");
                    workspace = arg;
                    break;
            }
        }

        if (maxIterations < 1)
            throw new ArgumentOutOfRangeException(nameof(maxIterations), "Max iterations must be at least 1.");

        return new AgentOptions(
            Path.GetFullPath(workspace),
            endpoint.TrimEnd('/'),
            model,
            maxIterations,
            prompt,
            showHelp);
    }

    public static void PrintHelp()
    {
        var help = """
            Code review and editing agent.

            Expands the single-tool OllamaSharp + Microsoft.Extensions.AI sample
            (ChatClientBuilder, OllamaApiClient, UseFunctionInvocation, AIFunctionFactory.Create)
            into a workspace agent with list, read, search, replace, write, and build tools.

            Usage:
              dotnet run -- [workspace] [options]

            Options:
              -w, --workspace <path>     Folder the agent may read and edit. Default: current directory.
              -e, --endpoint <url>       Ollama endpoint. Default: http://localhost:11434 or OLLAMA_ENDPOINT.
              -m, --model <name>         Ollama model with tool calling. Default: qwen3:8b or OLLAMA_MODEL.
              -p, --prompt <text>        Run one request and exit. Otherwise an interactive prompt is used.
                  --max-iterations <n>   Tool-calling round trips per request. Default: 24.
              -h, --help

            The model must support tools (qwen3:8b, llama3.1, mistral, and similar).
            Example:
              dotnet run -- --prompt "Review samples/BuggyCalculator.cs and fix the bugs."
            """;
        Console.WriteLine(help);
    }

    private static string Next(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Missing value for {option}.");
        index++;
        return args[index];
    }
}
