# CodeAgent

A local code-review and editing agent. You describe a change in plain language. A model running in [Ollama](https://ollama.com) decides which tools to call. Your C# code runs those tools and sends the results back until the model has an answer.

The original file is never overwritten. A fix for `BuggyCalculator.cs` is saved next to it as `BuggyCalculator.fixed.cs`.

## Architecture

```
You  -->  Program  -->  ReviewSession  -->  IChatClient  -->  Ollama (qwen3:8b)
                              |                    |
                              |                    +-- UseFunctionInvocation
                              |                              |
                              +-- TurnActivity               v
                                                     WorkspaceTools
                                                     (your methods)
```

| Piece | Role |
|---|---|
| `Program.cs` | Parses arguments, builds the chat client, registers tools, starts one prompt or an interactive session. |
| `ReviewSession` | Holds the conversation, the system prompt, and the rule that a "fix" request must actually edit a file. |
| `OllamaApiClient` | Talks to Ollama. It implements `IChatClient` from Microsoft.Extensions.AI. |
| `ChatClientBuilder.UseFunctionInvocation()` | When the model asks for a tool, this runs the matching C# method and feeds the result back. The model does not execute anything itself. |
| `WorkspaceTools` | The real actions: list, read, search, write a `.fixed` copy, and build. |
| `TurnActivity` | Remembers which tools ran in the current model call, so the session can tell a review apart from an edit. |

`AIFunctionFactory.Create` turns each public method into a tool schema. The `[Description]` attributes are what the model reads to decide when and how to call the method.

## Code flow

```
dotnet run -- --prompt "Review BuggyCalculator.cs and fix the bugs."
        |
        v
Parse options (model, endpoint, workspace)
        |
        v
Build IChatClient
  OllamaApiClient  ->  UseFunctionInvocation  ->  tools
        |
        v
ReviewSession sends: system prompt + your request
        |
        v
   +----+----------------------+
   | Model replies            |
   |   text only?  print it   |
   |   tool call?  run it     |
   +----+----------------------+
        |
        +-- ListFiles / ReadFile / Search     read the workspace
        +-- ReplaceInFile / WriteFile         write Name.fixed.ext beside the original
        +-- Build                             dotnet build into a temp folder
        |
        v
If you asked for a fix and no file was written, ask the model again
(up to 2 more times, and the next call must use a tool)
        |
        v
Print the model's summary and exit
```

One request can loop many times. After `ReadFile`, the model may sit quietly for several minutes before the next tool line. That wait is generation, not a hang. Leave the process running until you see `ReplaceInFile` or the final summary.

Ctrl+C cancels the turn. A long generation does not. The HTTP client timeout is disabled because `qwen3:8b` often needs more than the default 100 seconds between tools.

## Tools

| Tool | What it does |
|---|---|
| `ListFiles` | Lists text files. Skips `bin`, `obj`, `.git`, and similar folders. |
| `ReadFile` | Returns numbered lines as `N\|text`. The `N\|` prefix is not part of the file. |
| `Search` | Finds a literal string. |
| `ReplaceInFile` | Copies the original to a `.fixed` sibling, then replaces one exact snippet there. |
| `WriteFile` | Creates or overwrites that same `.fixed` sibling. |
| `Build` | Runs `dotnet build` with output in the temp folder, so it does not overwrite the running `CodeAgent.exe`. |

Paths that escape the workspace, or that sit under `bin`, `obj`, or `.git`, are rejected.

`*.fixed.cs` is excluded from compilation. `dotnet build` checks the project that contains the original file. It does not compile the `.fixed` copy, so a successful build does not by itself prove the fixed file compiles.

## Run it

1. Install [Ollama](https://ollama.com) and start it. It listens on `http://localhost:11434`.
2. Pull a model that supports tools:

   ```powershell
   ollama pull qwen3:8b
   ```

3. From this folder:

   ```powershell
   dotnet run -- --prompt "Review BuggyCalculator.cs and fix the bugs."
   ```

4. Wait for `[tool] ReplaceInFile`. Then compare the two files in `samples\`.

Success looks like this:

- `samples\BuggyCalculator.cs` is unchanged.
- `samples\BuggyCalculator.fixed.cs` contains the edits.
- The console shows `[tool] ReplaceInFile -> Updated BuggyCalculator.fixed.cs ... Left BuggyCalculator.cs unchanged.`

`samples\BuggyCalculator.cs` is the practice file. It divides by zero on an empty array, applies a discount twice, and drops the last value of a range.

### Interactive session

Omit `--prompt` and type requests at `>`:

```powershell
dotnet run
```

`/reset` clears the conversation, `/help` lists commands, `/exit` quits.

### Options

| Option | Default |
|---|---|
| `--workspace`, `-w` | Current directory |
| `--endpoint`, `-e` | `http://localhost:11434`, or `OLLAMA_ENDPOINT` |
| `--model`, `-m` | `qwen3:8b`, or `OLLAMA_MODEL` |
| `--prompt`, `-p` | None. One request, then exit. |
| `--max-iterations` | 24 tool round-trips per model call |
| `--help`, `-h` | Prints usage |

The model must support tool calling. `qwen3:8b` does. Thinking is turned off (`ReasoningEffort.None`) because `qwen3` otherwise returns an empty answer after the first tool call.

## Project layout

```
Program.cs                      startup and client wiring
ReviewSession.cs                conversation and "did it actually edit?" check
WorkspaceTools.cs               file and build tools
BuggyCalculator.cs      buggy input, left as-is
BuggyCalculator.fixed.cs   written by the agent when you ask for a fix
```
