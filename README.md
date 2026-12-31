# cslive

[日本語](https://github.com/yuto-trd/cslive/blob/main/README.ja.md)

Run C# projects straight from source, without building them. cslive is an interpreter with a JIT compiler, made for the development loop.

> cslive is new and at an early stage. Use it only to run code while you develop, and keep using `dotnet publish` for anything you ship.

```console
$ cslive                     # run the .csproj in the current folder
$ cslive src/App -- --port 8080
$ cslive watch src/App       # apply every save to the running app
$ cslive test src/App.Tests  # run the tests in a test project
$ cslive check src/App       # report compile errors without running
$ cslive tool.cs             # a single .cs file with no .csproj (needs .NET SDK 10 or later)
```

- **Method bodies are not compiled.** They are converted to an intermediate representation and interpreted. Only the functions and loops that run often are turned into native code, by a JIT compiler, while the app is running.
- **Nothing stays behind.** There is no daemon and no build server. Even if you kill `cslive`, the app does not outlive it. Later runs are fast because the converted code is cached on disk.
- **Your source tree stays clean.** cslive does not create `bin` or `obj`.

Messages are in English or Japanese, following the language that `dotnet` uses. Set `DOTNET_CLI_UI_LANGUAGE` to `en` or `ja` to choose one.

In a terminal, cslive shows progress and highlights errors with the source line. When its output is redirected or `NO_COLOR` is set, errors are plain lines in the same format as `dotnet build`.

## Install

You need the .NET 10 SDK or later.

```console
$ dotnet tool install --global cslive
```

To install from source:

```console
$ dotnet pack src/Cslive -c Release
$ dotnet tool install --global cslive --source ./artifacts
```

## Speed

Time from entering the command to the app exiting, including the app's own startup:

| Project | What was edited | `dotnet run` | `cslive` |
| --- | --- | ---: | ---: |
| One console app | Nothing | 0.96 s | 0.18 s |
| | A method body | 1.01 s | 0.81 s |
| | A declaration | 0.98 s | 0.96 s |
| 12 projects, 40,000 lines | Nothing | 2.57 s | 0.20 s |
| | A method body in the app | 2.57 s | 0.78 s |
| | A method body in a library everything references | 2.78 s | 0.79 s |
| | The public API of that library | 4.04 s | 1.19 s |

Under `cslive watch`, an edit to a method body does not restart the app. In the 12-project example, it takes effect about 0.08 seconds after you save the file.

[Beutl](https://github.com/b-editor/beutl) (Avalonia, 27 projects), comparing `dotnet build` with `cslive check`, without running the app:

| What was edited | `dotnet build` | `cslive check` |
| --- | ---: | ---: |
| A method body | 12.9 s | 1.9 s |
| A new private field | 13.1 s | 14.0 s |
| A new type in the app | 32.2 s | 15.2 s |
| A new public type in the core library | 72.9 s | 11.8 s |
| First run | 96.8 s | 108.7 s |
| First run in another Git worktree | 96.8 s | 11.0 s |

Once the JIT compiler has done its work, computation gets close to native speed:

| Workload | Native | `cslive` (after JIT) |
| --- | ---: | ---: |
| Recursive Fibonacci (35) | 71 ms | 111 ms |
| Loop, 100 million iterations | 303 ms | 389 ms |
| Primes up to 5 million | 40 ms | 57 ms |

Measured on Linux (a virtual machine with 4 cores of a Core i5-8400 and 8 GB of memory) with .NET SDK 11.0.101. The Beutl figures are single runs; the others are the best of several.

The gain starts with the second run. The first run has to analyze the projects and convert everything, so on large projects it is slower than `dotnet build`.

## Editing while the app runs

`cslive watch` puts your edits into the running app without restarting it. Windows stay open, fields keep their values, and event handlers that are already registered run the new code. This works for edits inside methods, including their lambdas and local functions.

cslive restarts the app by itself when an edit cannot be applied that way:

- A declaration, XAML, a resource or a project file changed.
- The entry point changed (`Main` or top-level statements). Edits inside its lambdas and local functions are applied without a restart.
- A lambda that is still in use now needs a variable that it did not capture before.

Calls that have already started finish with the old code. A method that ran once at startup, or a loop that never ends, does not pick up the edit until it is called again. To start over, press Ctrl+\\ in the terminal (Ctrl+Break on Windows).

User interfaces do not redraw by themselves. As with `dotnet watch`, an app can react to an update by declaring a [`MetadataUpdateHandler`](https://learn.microsoft.com/dotnet/api/system.reflection.metadata.metadataupdatehandlerattribute).

`cslive watch --no-hot-reload` restarts the app on every save. So does `cslive watch --native`.

## Running tests

`cslive test` runs test projects that are made for `dotnet test`, and also ones that are executables, such as xUnit v3. Write arguments for the test runner after the target:

```console
$ cslive test tests/App.Tests --filter Name~Parser
$ cslive watch test tests/App.Tests     # run the tests again on every save
```

xUnit v3 projects run with their own runner, which has its own options, such as `-method "*Parser*"` (`-?` lists them). `--filter` also works if the project references `Microsoft.NET.Test.Sdk` and `xunit.runner.visualstudio`, as with `dotnet test`.

Code coverage is not collected. Use `dotnet test` for that.

## How it works

1. **Evaluate.** MSBuild computes only the compiler arguments and references, and cslive caches them. MSBuild does not start again until a `.csproj` changes, or files other than `.cs` are added or removed.
2. **Convert.** The Roslyn that ships with your SDK checks for errors, and method bodies are converted to an intermediate representation (IR). cslive also emits a "shell" assembly that contains only the declarations. The CLR sees ordinary types, so reflection, dependency injection and JSON serialization work unchanged.
3. **Run.** cslive replaces itself with the app process (on Windows it starts a child process), and the engine (`Cslive.Runtime.dll`) interprets the IR. Functions called 30 times and loops that reach 1,000 iterations are compiled in the background and swapped in midway.

What has to be redone after an edit depends on where the edit is:

| Edited | Redone |
| --- | --- |
| A method body | Conversion of that file |
| A declaration (type, parameter, field and so on), or a `.cs` file added or removed | Conversion of that file and of the methods that use the declaration, plus the shell |
| A public API | The above, plus the referencing projects that use the API |
| A `.csproj`, or other files added or removed | The MSBuild evaluation, plus whatever its results change |

cslive decides whether code uses a changed declaration by the names that appear in it. It also follows indirect effects through base types and constants, and uses that do not spell out a name, such as `foreach`. When something changes that names cannot answer for, such as a `global using`, it converts everything again.

Source generators usually look only at declarations. After an edit to a method body, cslive reuses their previous output and runs only the generators that inspect method bodies. Projects that choose their `.cs` files with rules of their own, such as `<Compile Include="...*.cs" />`, are evaluated by MSBuild again when a `.cs` file is added or removed.

### Git worktrees

The first run in a worktree starts from the results of another worktree of the same repository. Only what differs between them is converted, and only the MSBuild evaluation is always repeated. This also saves disk space: for Beutl, a second worktree at the same commit added 51 MB to the cache, against 194 MB for the first.

After that, each worktree has its own cache, so you can run different branches side by side. `--native` does not use the results of other worktrees.

## What is not interpreted

The following stay in the shell as ordinary code, and the CLR runs them directly. Results are the same, but editing them means emitting the shell again. Pass `-v` to list the methods and the reasons.

- Methods that use ref structs such as `Span<T>`, pointers, or `ref` parameters and locals
- Methods that build expression trees (for example `Where(x => ...)` in EF Core), `dynamic`, and generic local functions
- Static constructors, finalizers, field initializers, and members of extension blocks
- Methods that turn an extension method into a delegate, as in `items.Contains`
- Code produced by source generators (including Razor and XAML)
- Entire projects that target .NET 7 or earlier, or that set `LangVersion` below 11

`cslive --native` runs everything natively, and `cslive --no-jit` interprets everything. **Use `--native` when you debug**, because breakpoints do not work in interpreted methods.

## What works

These have been checked with automated tests or real projects. The automated tests pass on Windows (x64), Linux (x64) and macOS (Apple silicon).

- Multi-project references, NuGet packages, native libraries, strong naming
- async/await, iterators, pattern matching, records, and syntax up to C# 14
- Exception stack traces with the original line numbers (including exceptions caught by a framework), and deep recursion
- Source generators, including ones in the same solution
- `.resx` and satellite resources, embedded resources, `CopyToOutputDirectory`
- ASP.NET Core (minimal APIs, Razor Pages, static assets) and `launchSettings.json`
- Avalonia 12 (including XAML compilation)
- Tests with NUnit, xUnit (v2 and v3) and MSTest, through `dotnet test` adapters or as executables
- WPF (including XAML that uses types from your own or referenced projects) and Windows Forms
- Apps that target .NET 8 to 11

Not supported: languages other than C#, WebAssembly, mobile, and .NET Framework.

## Differences from `dotnet run`

- **Warnings are not shown.** `TreatWarningsAsErrors` is ignored, and only real errors stop the run.
- **Post-build steps do not run.** Custom targets such as `AfterTargets="Build"` are skipped, and their names are printed at the first evaluation.
- **Custom files read during evaluation** may change unnoticed. Add `<CsliveInput Include="schema/**" />` to the `.csproj` to evaluate again when they change. `UpToDateCheckInput` works the same way.
- **IL weavers** such as Fody are not applied. cslive warns when it finds one.
- **Code that inspects where an exception came from gets different results.** `Exception.TargetSite`, `Exception.Source` and `new StackTrace(e).GetFrame(0)` can point at the engine. The `StackTrace` string and `ToString()` show your source locations.
- **Reflection cannot see the body of an interpreted method.** `MethodBase.GetMethodBody()` returns the small body in the shell, which only calls the engine. Use `--native` to run code that reads the IL of your own methods.
- **The `Method` of a delegate made from a lambda is a method of the engine.** Its parameters have the types and names that you wrote, but their attributes are missing, unless the lambda is converted to `Delegate` itself, as in ASP.NET Core's `MapGet`. To call it, use the delegate or `DynamicInvoke`, not `Method.Invoke`.
- **The app does not run in `bin`.** `AppContext.BaseDirectory` is inside the cache. The folders above it link to the contents of your repository, so code that reads `../../../TestData` or looks for the `.sln` file works.
  - A file that the app creates directly in one of these folders, such as `../../../result.txt`, stays in the cache. Inside your existing folders, such as `../../../TestData/result.txt`, it goes to the real place.
  - On Windows, creating these links needs developer mode or an administrator. Otherwise the app sees copies of the files directly in these folders (up to 16 MB each), and your subfolders are still linked.
- **Files for other platforms are left out.** NuGet packages often ship native libraries for other operating systems and CPUs (`runtimes/<RID>/`). .NET never loads them, so cslive does not copy them. Code that looks for those files itself will not find them.
- **Editing WPF XAML starts again from the MSBuild evaluation.** The XAML conversion needs the referenced projects, so they are built the standard way at that point. While it runs, WPF itself creates a `*_wpftmp.csproj` in the project folder.
- **Projects that run a tool from the same solution before compiling** need that tool to be built once with `dotnet build`.
- **Threads get larger stacks.** Interpreting uses a lot of stack, so the main thread gets 64 MB (the default on Windows) and other threads get 16 MB.

On macOS the cache is in `~/Library/Caches/cslive` (set `CSLIVE_HOME` to move it). Once a day, while it prepares an app, cslive removes what is no longer needed:

- Entries whose worktree or folder has been deleted
- Entries unused for a day whose project file is gone, or that another version of cslive made
- Entries unused for 14 days
- If the cache is larger than 20 GB, the oldest entries unused for a day

Entries that a running app uses are kept. `cslive clean` deletes everything, and `cslive clean <project or folder>` deletes only the entries for that project, or for all projects in that folder, such as a worktree.

The cache takes about as much disk space as `bin` and `obj`: 193 MB against 210 MB for Beutl, on a file system that shares the data of copied files, such as APFS or XFS. Every app and configuration that you run has its own cache.

## Development

Code comments are in Japanese. Write messages for users in English and Japanese, side by side. Logs and engine exceptions are in English only.

```console
$ dotnet run --project tests/Cslive.Tests
```

| Location | Role |
| --- | --- |
| `src/Cslive/Cli` | Arguments, launching the app, `watch` |
| `src/Cslive/Evaluation` | MSBuild evaluation, and deciding when to repeat it |
| `src/Cslive/Preparation` | Cache management, and conversion order across projects |
| `src/Cslive/Compilation` | Calling Roslyn, source generators, Avalonia XAML |
| `src/Cslive/Interpretation` | Converting C# to IR, and generating the shell |
| `src/Cslive/Running` | Layout of the run folder, and launch profiles |
| `src/Cslive.Runtime` | The engine inside the app (interpreter and JIT compiler) |
| `src/Cslive.MSBuild` | Targets and tasks loaded into MSBuild during evaluation |
| `src/Shared` | IR and data formats shared by the parts above |
| `tests/Corpus` | Programs whose interpreted and JIT-compiled results are compared with native results |

When you add support for a language feature, add an example to `tests/Corpus`. The tests check that running natively, interpreting only, compiling from the start, and switching midway all give the same results. When you change how the effects of a declaration edit are tracked (`Interpretation/Incremental`), add an example edit to `ConversionTests`.

Environment variables for troubleshooting: `CSLIVE_JIT` (`off`, `always`, or `calls,iterations`), `CSLIVE_JIT_LOG=1` (log JIT activity), `CSLIVE_DUMP=1` (print the IR), `CSLIVE_DEBUG=1` (include engine frames in stack traces) and `CSLIVE_TRACE=1` (time each phase).

## License

[MIT](https://github.com/yuto-trd/cslive/blob/main/LICENSE)
