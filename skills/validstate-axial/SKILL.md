---
name: validstate-axial
description: How to write F# effects with Axial 0.19 (Flow, FlowStream, Deferred, Queue, Cache, Axial.FileSystem, Axial.Configuration, Axial.Process, Axial.Network, Axial.ElmishFlows) under Axial.Guardrails. Use when writing or reviewing F# code that reads files or configuration, starts processes, talks to sockets, waits, times out, cancels, cleans up, runs background work, or uses Task, CancellationToken, TaskCompletionSource, locks or threads in an Axial project; when designing an Axial service or bridging flows into Elmish; when a build reports AXG001-AXG014; or when adding or upgrading Axial.
---

# Axial, the validstate way

Checked against Axial 0.19.0 (all `Axial.*` packages share one version). Axial is pre-1.0 and minor versions remove APIs: if the project pins another version, check signatures before copying.

**Look up every Axial function you are not sure of; do not guess names or argument order.** `dotnet axial api Flow.timeout` prints the signature, notes and an example from the packages this project uses (Look up exact signatures, below).

`Flow<'env, 'error, 'value>` is a cold description of work: what it may touch, how it can fail, what it gives. Nothing runs until a boundary starts it.

Read these when you need them:

- [reference.md](reference.md): project setup, configuration, services, sockets, streams, long-lived services, Elmish, tests, and what changed since 0.11.
- [guardrails.md](guardrails.md): the AXG rules, claims and allowances, policy review.

## Stopping and cleanup

Most serious bugs in Axial code are here. A flow can end three ways: success, a typed failure (`Cause.Fail`), or neither: it was interrupted (`Cause.Interrupt`) or it hit a bug (`Cause.Die`).

**1. The flow's own interruption is the only stop signal.** Do not keep a `CancellationToken` or a "stopping" flag in the environment, a record or a class beside the one Axial passes: the two will disagree. To check inside a long loop, use `Flow.ensureNotCanceled`. To stop something, interrupt its fiber, race it, or time it out. A token appears only inside the function given to `Flow.attemptTask` or `Flow.fromTask`, and goes straight to the .NET call.

**2. An interruption must stay an interruption.** `Flow.exit` and `Flow.foldCauseFlow` hand you interruption as a value. A catch-all on `Exit.Failure` then turns "stop" into an ordinary error, and the caller recovers, retries or continues. Test `Cause.isInterrupted` first and pass it on:

```fsharp
let attemptStep (step: Flow<'env, StepError, unit>) : Flow<'env, StepError, StepOutcome> =
    flow {
        match! Flow.exit step with
        | Exit.Success () -> return Done
        | Exit.Failure cause when Cause.isInterrupted cause -> return! Flow.ofExit (Exit.Failure cause)
        | Exit.Failure cause -> return NotDone(Cause.prettyPrint _.ToString() cause)
    }
```

If you only care about the typed error, use `Flow.recover`, `Flow.fold` or `Flow.mapError`: they never see an interruption.

**3. Work that must happen although the flow was stopped goes in a finalizer.** `Flow.recover` is not cleanup: an interruption skips it, and its handler can itself be interrupted. These run without the flow's cancellation and keep the original outcome:

| Need | Use |
| --- | --- |
| Always, whatever happened | `Flow.ensuring finalizer` |
| Depends on how it ended (commit or roll back; close on any failure) | `Flow.onExit (fun exit -> ...)` |
| Only when it was stopped | `Flow.onInterrupt handler` |
| Release something acquired, across several calls | `Flow.scopeAcquireRelease acquire release` inside `Flow.scoped`, or a `Resource` |
| Dispose within one block | `use` / `use!` |

A finalizer cannot fail with a typed error, so handle its errors inside it. Nothing can interrupt it from outside either, so give it a time limit:

```fsharp
let runMachine (work: Flow<'env, StepError, unit>) (switchOff: Flow<'env, StepError, unit>) =
    work
    |> Flow.onExit (function
        | Exit.Success () -> Flow.succeed ()
        | Exit.Failure _ ->
            switchOff
            |> Flow.timeout (TimeSpan.FromSeconds 5.0) SwitchOffTimedOut
            |> Flow.recover (fun error -> Log.error $"Could not switch off: {error.ToString()}"))
```

**4. A write you have sent may still take effect after you cancel it.** Cancelling the .NET call stops your waiting, not the device or server. Before compensating (switching off, rolling back), let a write that has begun finish, within a limit. Otherwise the late write can land after the compensation and undo it.

```fsharp
/// Once `write` has begun, a stop waits for it to end. A stop that came first prevents it.
let finishOnceBegun (limit: TimeSpan) (write: Flow<'env, StepError, unit>) : Flow<'env, StepError, unit> =
    flow {
        do! Flow.ensureNotCanceled
        let! ended = Deferred.make ()

        // onExit supplies the region without cancellation; the write's own result travels through `ended`.
        do!
            Flow.succeed ()
            |> Flow.onExit (fun _ ->
                write
                |> Flow.timeout limit WriteTimedOut
                |> Flow.exit
                |> Flow.bind (fun exit -> Deferred.complete exit ended |> Flow.ignore))

        return! Deferred.await ended
    }
```

After `WriteTimedOut` you do not know whether it took effect: read the state back, or compensate in a way that is right either way.

**5. "Why did it end" is a `Deferred` that fails once.** It replaces a stopped flag, a token source and a nullable reason. The first reason wins, everyone waiting sees it, and racing against it stops the work:

```fsharp
let untilEnded (ended: Deferred<EndReason, Never>) (work: Flow<'env, EndReason, 'value>) : Flow<'env, EndReason, 'value> =
    work |> Flow.race (Deferred.await ended |> Flow.map Never.absurd)

/// Callable from a plain .NET callback. False when it had already ended for another reason.
let finish (reason: EndReason) (ended: Deferred<EndReason, Never>) : bool = Deferred.failNow reason ended
```

`Flow.race` gives the first to finish, whether it succeeded or failed; it interrupts the other and waits for its cleanup. `Flow.timeout` waits for cleanup too.

## If you are about to write X, write Y

| .NET | Axial |
| --- | --- |
| `TaskCompletionSource` | `Deferred.make`, `Deferred.await`; in a callback `Deferred.succeedNow`, `Deferred.failNow` |
| `CancellationTokenSource` | `Flow.timeout`, `Flow.race`, or `Flow.fork` with `Fiber.interrupt`; newest-wins is `Flow.forkReplacing` |
| `Task.WhenAny` with `Task.Delay` | `Flow.timeout`, `Flow.timeoutOption` |
| `Task.WhenAny` | `Flow.race` |
| `Task.WhenAll` | `and!` in `flow { }`; `Flow.traversePar` over a list |
| `Task.Run` | `Flow.fork` to start work; `Flow.runOn RunOn.ThreadPool` to move it; `Flow.attemptBlocking` for a blocking call |
| `Thread` | `Flow.runOn RunOn.DedicatedThread` |
| `Thread.Sleep`, `Task.Delay` | `Flow.sleep`; to wait for a fact, `Deferred.await` or `SubscriptionRef.awaitWhere` |
| `SemaphoreSlim`, a lock held for a turn | `Semaphore.make`, `Semaphore.withPermit` |
| `BlockingCollection`, `Channel` | `Queue.bounded`, `Queue.offer`, `Dequeue.take`; in a callback `Queue.tryOffer` |
| `lock` around mutable state | `Ref.make`, `Ref.update`, `Ref.modify` (`open Axial.State`) |
| `Stopwatch` | `Clock.timed`, `Clock.elapsed` |
| `DateTime.UtcNow`, `Guid.NewGuid()`, `Random()` | `Clock.now`, `Guid.newGuid`, `Random.nextDouble` |
| `File.*`, `Directory.*` | `FileSystem.*`; `Files.writeAllTextAtomic` to replace a file |
| `FileSystemWatcher` | `Files.watch` |
| `Console.*` | `Console.writeLine`, `Console.readLine` (Axial.Console) |
| `Process.Start` | `Process.commandArgs` with `Process.toFlow`; to open a URL or document, `Process.shellOpen` |
| `Environment.GetEnvironmentVariable` | In the host only: `ConfigSource.environment`, loaded once into a typed configuration. Elsewhere, take the settings as a parameter |
| `Environment.ProcessorCount` | `Parallelism.ofProcessors`, `Parallelism.count` |
| `TimeZoneInfo.Local` | `TimeZone.local` |
| `new HttpClient` per call | `IHttp` from Axial.HttpClient, over one shared client |

A fork belongs to the scope it was made in and is interrupted when that closes.

## The environment holds authority, not the runtime

Same Flow, different application environment and runtime platform. `'env` is a record of what the application may touch: files, HTTP, processes, console, your own services, plus loaded values. The clock, random numbers, GUIDs, logging, culture and time zone come from the runtime, never from `'env`:

```fsharp
type AppEnv =
    { FileSystem: IFileSystem
      Settings: Settings }      // a value, loaded and validated once at startup

    interface IHasFileSystem with
        member this.FileSystem = this.FileSystem

let stampReport (folder: string) : Flow<'env, FileSystemError, unit> when 'env :> IHasFileSystem =
    flow {
        let! now = Clock.now
        do! Log.info "Writing the report"
        let stamp = now.ToString("O", CultureInfo.InvariantCulture)
        do! Files.writeAllTextAtomic (Path.Combine(folder, "report.txt")) stamp
    }
```

Tests replace the runtime with `Flow.runTest`, `Flow.withClock`, `Flow.withRandom`, `Flow.withGuid` or `Flow.withLogSink`, and the environment with another record. Read it with `Flow.env` (all of it) or `Flow.envWith _.Settings`. Constrain reusable code by what it needs (`'env :> IHasFileSystem`), not by the concrete record.

## Writing flows

- `let!` is sequential. `let! a = x` followed by `and! b = y` runs both in parallel; the first failure wins and the other is interrupted and cleaned up. Do not use `and!` when order matters.
- Map a library's error into your own union where you call it: `|> Flow.mapError ReadFailed`.
- `Flow.fold onSuccess onError` takes plain functions. If a handler returns a flow, use `Flow.foldFlow` or `Flow.recover`. A flow returned by a plain handler is a value nobody runs, and it can compile.
- `Flow.attemptTask`, `attemptAsync` and `attemptBlocking` give thrown exceptions as the typed error `exn`; `fromTask`, `fromAsync` and `fromBlocking` treat them as bugs. A raw `Task` does not bind in `flow { }`.
- Never `raise` or `failwith` in `flow { }`: `return! Flow.fail error`, or `Flow.die` for a bug.
- Give each error union its own `ToString`. The generated one uses reflection, which NativeAOT removes. In `$"..."`, give every hole a string (`{string count}`, `{error.ToString()}`): any other hole goes through `printf`.
- Never name a value `flow`, `stm` or `layer`: it hides the builder.
- A generic flow without parameters needs explicit type parameters, or F# reports the value restriction: `let load<'env when 'env :> IHasFileSystem> : Flow<'env, Never, Settings> = ...`

## Before you say it is done

**Fast Guardrails are not a check.** An ordinary build runs 7 of the 14 rules (`raw-effect`, `raise-in-flow`, `shared-fixture`, a literal `%A` for `reflection-format`, `raw-concurrency`, `guessed-wait`, `task-surface`), on changed files, from syntax alone, and only hints. It never runs `cancel-none` (AXG011) or `dropped-work` (AXG012), the ones that point at cancellation bugs. A clean fast build proves nothing. Run the typed set, and keep it in the project's own check and CI:

```sh
dotnet build -p:AxialGuardrailsMode=Full
```

For a finding, in this order: use the Axial operation; else, if the file's whole job is that capability, claim it on its `Compile` item; else allow the one call with a reason, or a `gap:` name when Axial lacks the feature. Tell the human about every claim and allowance you added. Never silence a finding just to get green, and never run `axial policy approve` or a baseline command, or edit `Axial.Guardrails.lock`: those are the human's. Details in [guardrails.md](guardrails.md).

Then test the stopping paths: interrupt the work midway and assert the cleanup ran (reference.md, Tests).

## Look up exact signatures

```sh
dotnet axial api Flow.timeout          # one function: signature, notes, example
dotnet axial api Flow                  # everything in a module or package
dotnet axial api --find "time limit"   # when you do not know the name
```

It works offline and reads the versions that the project restored, so it is right where memory and web pages may not be. It comes with `Axial.Tool` 0.19 or later; add `--project <path>` when the project is in another folder. Every Guardrails finding ends with the lookup for its replacement: run it before you write the fix. `dotnet axial init --agents` puts this rule in the project's `AGENTS.md`.

https://adz.github.io/Axial/llms.txt is the index for agents; the docs are at https://adz.github.io/Axial/. The XML files in the NuGet cache (`~/.nuget/packages/axial/<version>/lib/`) match the version you build against. [Log Dug](https://github.com/adz/logdug) is a full application built this way.
