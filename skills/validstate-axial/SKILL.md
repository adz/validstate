---
name: validstate-axial
description: How to write F# effects with Axial (Flow, FlowStream, Queue, Hub, Cache, App, Axial.FileSystem, Axial.PlatformService) under Axial.Guardrails at error severity. Use when writing or reviewing F# code that reads files, the clock or environment variables, streams or searches data, runs background or long-lived work, designs an Axial service, or bridges flows into Elmish; when a build fails with AXG001-AXG014; or when adding Axial to a project.
---

# Axial, the validstate way

Axial makes a workflow's dependencies and expected failures part of its type: `Flow<'env, 'error, 'value>`. A flow is a cold description; nothing runs until a boundary starts it.

## Set up a project

Install the tool once (`dotnet tool install Axial.Tool`), then run `axial init` (or `axial init --ci github|gitlab|bitbucket|other`) to create `Axial.Guardrails.toml`, `Axial.Guardrails.baseline` and `Axial.Guardrails.lock`. Keep the package reference:

```xml
<ItemGroup>
  <PackageReference Include="Axial.Guardrails" PrivateAssets="all" />
</ItemGroup>
```

Reference `Axial`, plus `Axial.FileSystem` and `Axial.PlatformService` when you touch files, the clock, or environment variables. Referencing a package switches its guardrail on.

Prove the analyzer is live before trusting a clean build. Add a throwaway file that calls `System.IO.File.Exists "x"` and `System.DateTime.Now`, build, expect two `AXG001` errors, then delete the file.

## Model the environment as one record of services

```fsharp
type AppEnv =
    { FileSystem: IFileSystem
      Clock: IClock
      EnvironmentVariables: IEnvironmentVariables
      Files: IFiles }                   // your own services sit beside Axial's
    interface IHasFileSystem with member this.FileSystem = this.FileSystem
    interface IHasClock with member this.Clock = this.Clock
    interface IHasEnvironmentVariables with member this.EnvironmentVariables = this.EnvironmentVariables
    interface IHasFiles with member this.Files = this.Files
```

Services that own state (caches, queues, hubs) are built by a flow inside a long-lived scope; see "Host long-lived services" below.

Define your own `IHasX` interface for each app service, so library-style code can ask for `'env when 'env :> IHasFileSystem and 'env :> IHasArchives` rather than the concrete record. `PlatformEnv.live` is the only place that names platform implementations; an application `Layer` builds `AppEnv` from it. Tests override the platform record before starting the same layer: `{ PlatformEnv.live () with EnvironmentVariables = EnvironmentVariables.fromPairs [ "APPDATA", temp ] }`.

## Write flows

```fsharp
let readConfig (path: string) : Flow<'env, ConfigError, Config> when 'env :> IHasFileSystem =
    flow {
        let! text = FileSystem.readAllTextAsync path |> Flow.mapError ReadFailed
        let! config = Flow.attemptBlocking (fun _ -> parse text) |> Flow.mapError ParseFailed
        return config
    }
```

- `FileSystem.*` returns `Flow<'env, FileSystemError, _>`. Map it into your own error union at once.
- `Flow.fromBlocking` runs CPU-heavy or synchronous work on the thread pool; thrown exceptions become defects. `Flow.attemptBlocking` puts them in the typed error channel as `exn`.
- `Flow.orElseWith` recovers but keeps the same error type. To recover into a new error type, use `Flow.fold onSuccess onError` (plain values) or `Flow.recover handler` (when recovery itself runs a flow). For "missing file means defaults": `load |> Flow.fold Some (fun _ -> None)`.
- `Flow.fold` and `Flow.recover` handle only the typed failure; defects and interruption pass straight through. A recovery handler that returns a default will not swallow a shutdown request.
- `Flow.widenError` lifts a `Flow<_, Never, _>` into any error type.
- `for x in xs do do! step x` works inside `flow { }`, including recursion (`let rec visit node = flow { ... do! visit child }`).
- Give each error union a hand-written `ToString`. Guardrails AXG006 rejects `string error` or `$"{error}"` otherwise, because the generated `ToString` uses reflection that NativeAOT removes.

### Value restriction

A flow with no parameters and generic `'env` is a value, and F# rejects it. Make the type parameter explicit:

```fsharp
let load<'env when 'env :> IHasEnvironmentVariables and 'env :> IHasFileSystem> : Flow<'env, Never, Settings> = flow { ... }
```

## Run flows at the boundary

- `Flow.run env flow` blocks and returns `Exit<'value, 'error>` (tests, scripts).
- `Flow.toAsync env flow` is cold; use it at non-Elmish asynchronous boundaries. Elmish commands use `Cmd.OfFlow` below.
- `flow.StartAsTask(env, cancellationToken)` starts now with a token you control. Use it for cancellable work such as a search that a newer search replaces.
- Render failures with `Cause.prettyPrint (fun e -> e.ToString()) cause`. When the flow cannot fail (`Flow<_, Never, _>`), use `Never.absurd` in place of a throwaway `fun _ -> ""` error handler.

### Elmish bridge

Use `Axial.ElmishFlows` rather than hand-written tasks and cancellation. Create one `ElmishRuntime` per program with a `Post` function for the UI thread. Its commands run in the runtime's root scope and post results before dispatching:

```fsharp
open Axial.ElmishFlows

let loadCmd runtime =
    Cmd.OfFlow.either "load" runtime loadData DataLoaded LoadFailed

let saveCmd runtime data =
    Cmd.OfFlow.attempt "save" runtime (saveData data) SaveFailed
```

Long-running streams are subscriptions. Elmish disposal interrupts the stream without blocking its dispatch thread:

```fsharp
let subscriptions runtime model : Sub<Msg> =
    let stream = events |> FlowStream.map EventReceived
    Sub.OfFlowStream.subscribe [ "events" ] runtime stream (fun error -> StreamFailed(error.ToString()))
```

For latest-wins commands use `Cmd.OfFlow.Latest.either`; for a finite `Flow<_, Never, unit>` that dispatches nothing use `Cmd.OfFlow.start`. Always handle a typed failure before `start`. A program-lifetime stream is a `Sub.OfFlowStream` subscription, not a never-completing command. Supply the UI `Post` function in `ElmishRuntimeOptions`; do not put it in `AppEnv`. Elmish dispatch is not designed for concurrent callers.

For a debounce, sleep through the clock service instead of `Task.Delay` (AXG001): `Flow.sleep (TimeSpan.FromMilliseconds 220.0)` and then dispatch a message that carries a generation number, so stale timers are ignored.

## Prefer streams for anything that is a sequence

If work produces many values over time (walking a tree, reading a file's lines, search results, file changes, progress), write it as a `FlowStream` rather than a recursive flow with a callback and a mutable counter. Streams give you back-pressure, early stop, parallelism and cleanup for free:

```fsharp
let lines node : FlowStream<'env, FilesError, string> =
    FlowStream.using (reader node) (fun reader ->            // released when the consumer stops, however it stops
        FlowStream.repeatFlow (Flow.fromBlocking (fun _ -> readBatch reader))
        |> FlowStream.takeWhile (fun batch -> batch.Length > 0)
        |> FlowStream.collect FlowStream.fromSeq)            // batch syscalls; one Flow per line is slow

let walk descend root =                                      // lazy: a folder is listed only when pulled past
    FlowStream.unfoldFlow (function
        | [] -> Flow.succeed None
        | node :: rest when isContainer node && descend node ->
            children node |> Flow.fold (fun found -> Some(node, found @ rest)) (fun _ -> Some(node, rest))
        | node :: rest -> Flow.succeed (Some(node, rest))) [ root ]

let search pattern root =
    walk descend root
    |> FlowStream.filter isSearchable
    |> FlowStream.indexed                                     // keep tree order for display
    |> FlowStream.mapFlowPar (Parallelism.bounded 4) (fun (order, node) -> fileHits pattern order node)
    |> FlowStream.scan (fun (totals, _) found -> next totals found) (empty, false)
    |> FlowStream.takeWhile (fun (_, capped) -> not capped)   // ending the stream stops the walk and in-flight files
```

Useful operators: `debounce` + `switchMapFlow` for search-as-you-type (a newer value interrupts the running flow), `groupedWithin size window` to batch UI updates, `throttle` for progress or file-change bursts, `runTryHead` to stop at the first value. `mapFlowPar` emits in completion order; carry an index if order matters.

## Host long-lived services in an application root

`Cache`, `Queue`, `Hub` and `Hub.subscribe` belong to the scope they were made in. A `Flow.run` per command closes its scope when it returns, so services made there die with it. In an Elmish app, provision them with a `Layer` inside `ElmishRuntime.startLayer`; it asynchronously returns only after the environment exists and keeps every resource alive until runtime shutdown:

```fsharp
let appLayer : Layer<PlatformEnv, Never, AppEnv> =
    Layer.fromFlow (flow {
        let! files = Files.make
        let! commands = Queue.sliding 1
        let! platform = Flow.env
        return { ... Files = files; SearchCommands = commands }
    })

let start platform post =
    ElmishRuntime.startLayer
        { Post = post
          OnDefect = fun defect -> post (fun () -> raise (InvalidOperationException defect.Rendered))
          HistoryCapacity = 32 }
        appLayer
        platform
```

Await startup before constructing the Elmish program or showing its first frame. The host must retain cancellable ownership of provisioning: if shutdown wins the startup race, a runtime that appears later must be stopped by that owner without posting cleanup back to an event loop that may already have exited. On shutdown, let the host await `runtime.Stop()` while its event loop remains free; do not synchronously wait on the UI thread. Inject the host's delay/deadline operation into lifecycle coordination so timeout tests control it without wall-clock races. In Avalonia, use `WindowClosingEventArgs.CloseReason` to distinguish `OSShutdown` and never cancel an OS/session shutdown. `StopAndWait` and `IDisposable` are for non-UI boundaries.

- Commands from UI code go in with synchronous `Queue.tryOffer`. Let `Sub.OfFlowStream.subscribe` own the program-lifetime stream that dequeues and produces result messages. Use a `Hub` when a separately provisioned service must publish to one or more subscriptions.
- `Cache.make` needs `'env :> IHasClock`. A cache whose lookup needs the cache itself (nested archives) can hold it in a `ref` set right after `Cache.make`. `Cache` has no expiry or size cap; keep a small LRU of keys and `Cache.invalidate` the oldest.
- Outside Elmish, `App.startWith platform build` is the corresponding asynchronous way to publish built services while keeping their scope open.

## Designing an Axial service

Keep the interface to the primitives that need platform access or shared state, and compose everything else in the module, so a fake implements a few members:

```fsharp
type IFiles =
    abstract Children: Node -> Flow<unit, FilesError, Node list>
    abstract OpenRead: Location -> Flow<unit, FilesError, Stream>
    abstract Watch: Location -> FlowStream<unit, FilesError, FileChange>
type IHasFiles = abstract Files: IFiles

[<RequireQualifiedAccess>]
module Files =
    let service<'env, 'error when 'env :> IHasFiles> : Flow<'env, 'error, IFiles> = Flow.envWith _.Files
    let children node : Flow<'env, FilesError, Node list> when 'env :> IHasFiles =
        flow { let! files = service in return! files.Children node |> Flow.localEnv ignore }
    let readText, reader, lines, walk, watch = ...        // built from the three primitives
    let make<'env when 'env :> IHasFileSystem and 'env :> IHasClock> : Flow<'env, Never, IFiles> = ...
```

Interface members take `unit` as their environment because the live implementation captures what it needs when `make` runs; `Flow.localEnv ignore` adapts them to any caller. Wrap platform callbacks (a `FileSystemWatcher`) as a `Resource` that owns the handle, feed a `Queue` with `Queue.tryOffer` from the callback, and expose `FlowStream.fromDequeue` inside `FlowStream.using`.

## Guardrail quick reference

| Code | Meaning | Fix |
| --- | --- | --- |
| AXG001 | Direct ambient effect (File, Directory, DateTime.Now, Stopwatch, Task.Delay, Thread.Sleep, Environment, Console, Random, Guid.NewGuid) | Use the service (`FileSystem.*`, `Clock.now`, `Flow.sleep`, `EnvironmentVariables.tryGet`). |
| AXG002 | An allow directive that suppresses nothing | Delete it. |
| AXG003 | `raise`/`failwith` inside `flow { }` | `return! Flow.fail error`, or `Flow.die` for a defect. |
| AXG004 | Module-level `let` value in an xUnit test module | Make it a function: `let fixture () = ...`. |
| AXG005 | `fun _ -> task` discarding the cancellation token in `Flow.fromTask`/`ColdTask` | Pass the token through. |
| AXG006 | Reflection formatting (`%A`, `string` on a union or record without a `ToString` override) | Override `ToString`, or format fields explicitly. |
| AXG007 | `Flow.fork` (or another fork) of a flow that acquires a scoped resource and returns it, so the fiber releases it on exit | Acquire it with `Flow.forkResource`, or with `Flow.zipPar`/`sequencePar` so it moves to the caller's scope. |
| AXG008 | Returning a scope-owned service (`Queue.makeScoped`, `Hub.makeScoped`, `Hub.subscribe`, `Cache.make*`) from `Flow.run`/`RunSynchronously`/`StartAsTask`, whose scope closes on return | Use the service inside the flow, or keep its owning scope open (an `App` root or a `Layer`). |
| AXG009 | Raw concurrency (`Task`, `Thread`, `ThreadPool`, `TaskCompletionSource`, `CancellationTokenSource`) outside a capability-role module | Use Flow concurrency rather than raw TPL coordination; move an OS bridge into a capability-role module. |
| AXG010 | A catch-all handler that ignores the exception | Narrow the catch to the specific exception type(s), for example `\| :? FileNotFoundException ->`. A typed catch need not use the exception value. |
| AXG011 | Work made uncancellable with `CancellationToken.None` | Use the runtime's uninterruptible cleanup primitive instead of `CancellationToken.None`. |
| AXG012 | Concurrent work that is discarded (not awaited and not retained) | Await it, or retain and join its owning fiber. |
| AXG013 | Waiting on elapsed time instead of a fact (`Task.Delay`, `Thread.Sleep` as a synchronisation primitive) | Wait for a fact, not elapsed time: complete a `Deferred`/`TaskCompletionSource` and wait with a deadline, or step the test clock. |
| AXG014 | Raw `Task`/`ValueTask` outside the boundary edge | Move it to the boundary, or use `Flow.fromTask`/`attemptTask` so the workflow owns it. |

**Never add an `// axial-allow-*` directive to silence an error.** Move the effect into a service on the env and call it through the env. At a host boundary, prefer the host's asynchronous startup and shutdown hooks rather than suppressing a blocking effect.

`TimeZoneInfo.Local` and `System.IO.Path` are not flagged. `IFileSystem` members (`fs.DirectoryExists`, `fs.GetCurrentDirectory()`) are the sanctioned way to do synchronous checks at a boundary.

## Look up exact signatures

Before guessing an overload or a constraint, read the API reference. Hidden requirements (for example `Cache.make` needing `'env :> IHasClock`) show up there and in compile errors, not in the type at a glance.

- API index for agents: https://adz.github.io/Axial/llms.txt
- Docs: https://adz.github.io/Axial/

[Log Dug](https://github.com/adz/logdug), a log viewer built on all of these libraries, is the complete worked example these notes come from. The `Files` service, the runtime root and the search pipeline sketched above are in its `src/LogDug.Core/Files/`, `Runtime.fs` and `Search.fs`.
