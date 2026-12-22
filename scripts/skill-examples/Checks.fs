/// Runs the examples about stopping and cleanup from skills/validstate-axial, so that what the skill says about them
/// stays true. check-skills.py compiles this after the skills' own code.
module Skills.Checks

open System
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open Axial
open Axial.State
open Skills.validstate_axial_reference
open Skills.validstate_axial_SKILL // last: both documents declare the same helper types, and most checks use these

let mutable failures = 0

let check name passed detail =
    if not passed then failures <- failures + 1
    Console.WriteLine((if passed then "PASS " else "FAIL ") + name + (if passed then "" else ": " + detail))

let run (work: Flow<unit, Never, 'value>) : 'value = work |> Flow.run () |> Exit.getOrThrow

/// Starts the work, stops it once it says that it has begun, and gives its exit.
let stopMidway (work: Deferred<Never, unit> -> Flow<unit, 'error, 'value>) =
    flow {
        let! begun = Deferred.make ()
        let! fiber = Flow.fork (work begun)
        do! Deferred.await begun |> Flow.widenError
        return! Fiber.interrupt fiber
    }

let interrupted exit =
    match exit with
    | Exit.Failure cause -> Cause.isInterrupted cause
    | Exit.Success _ -> false

let hasBegun (begun: Deferred<Never, unit>) = Deferred.succeed () begun |> Flow.ignore

/// Prints the rules of an Axial.Guardrails analyzer, one "code name" per line.
let printRules (library: string) =
    let rules = Reflection.Assembly.LoadFrom(library).GetType("Axial.Guardrails.RuleNames", true).GetProperty("all").GetValue null
    for code, name in rules :?> (string * string) list do
        Console.WriteLine(code + " " + name)

let checkExamples () =
    let events = Collections.Concurrent.ConcurrentQueue<string>()
    let note (text: string) = Flow.sync (fun () -> events.Enqueue text)
    let pause () = Flow.sleep (TimeSpan.FromMilliseconds 50.0)

    let recorded () =
        let text = String.Join(", ", events)
        events.Clear()
        text

    // attemptStep keeps an interruption, and turns only the other failures into a value.
    let stopped = stopMidway (fun begun -> attemptStep (hasBegun begun |> Flow.bind (fun () -> Flow.never))) |> run
    check "an interrupted step stays interrupted" (interrupted stopped) (string stopped)
    let refused = attemptStep (Flow.fail (Refused "no")) |> Flow.mapError (fun _ -> ()) |> Flow.run ()
    check "a failed step is a value" (match refused with Exit.Success(NotDone _) -> true | _ -> false) (string refused)

    // The claim behind "Flow.recover is not cleanup".
    stopMidway (fun begun ->
        hasBegun begun
        |> Flow.bind (fun () -> Flow.never)
        |> Flow.recover (fun (_: StepError) -> note "recovered"))
    |> run
    |> ignore

    check "recover does not see an interruption" (recorded () = "") "the handler ran"

    // The clean-up waits, so it would be cut short if the stop reached it.
    let switchOff = pause () |> Flow.bind (fun () -> note "off")

    let machine =
        stopMidway (fun begun -> runMachine (hasBegun begun |> Flow.bind (fun () -> Flow.never)) switchOff) |> run

    check "switching off finishes although the work was stopped" (recorded () = "off") "it did not finish"
    check "and the work still counts as interrupted" (interrupted machine) (string machine)

    // A write in flight lands before the compensation, not after it.
    let write begun = hasBegun begun |> Flow.bind (fun () -> pause ()) |> Flow.bind (fun () -> note "written")
    let limit = TimeSpan.FromSeconds 5.0
    let writing = stopMidway (fun begun -> runMachine (finishOnceBegun limit (write begun)) (note "off")) |> run
    let order = recorded ()
    check "a write that has begun finishes first" (order.StartsWith "written") order
    Console.WriteLine $"     order: {order}; exit: {writing}"
    let slow = finishOnceBegun (TimeSpan.FromMilliseconds 20.0) (Flow.never) |> Flow.run ()
    check "a write has a limit" (match slow with Exit.Failure(Cause.Fail WriteTimedOut) -> true | _ -> false) (string slow)

    // The first reason wins, and stops the work.
    let ended = Deferred.make () |> run
    let first, second = finish TooSlow ended, finish ClosedByUser ended
    let reason = untilEnded ended (Flow.never: Flow<unit, EndReason, unit>) |> Flow.run ()

    check
        "the first reason wins"
        (first && not second && (match reason with Exit.Failure(Cause.Fail TooSlow) -> true | _ -> false))
        (match reason with
         | Exit.Failure(Cause.Fail TooSlow) -> "both calls gave the same answer"
         | _ -> "another exit")

    // A device that answers with what it got, except that it stays silent for a zero.
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()

    let mutable connections = 0
    let clients = ResizeArray<Task>()

    let rec serve () : Task =
        task {
            let! client = listener.AcceptTcpClientAsync()
            Interlocked.Increment &connections |> ignore

            clients.Add(task {
                use client = client
                let stream = client.GetStream()
                let buffer = Array.zeroCreate<byte> 1
                let mutable count = 1

                while count > 0 do
                    let! read = stream.ReadAsync(buffer, 0, 1)
                    count <- read
                    if read > 0 && buffer[0] <> 0uy then do! stream.WriteAsync(buffer, 0, 1)
            })

            return! serve ()
        }

    let server = serve ()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    let connection = Ref.make Closed |> run
    let device = Device("127.0.0.1", port, Semaphore.make 1 |> run, connection)
    let answers = flow {
        let! a = device.Ask([| 7uy |], 1)
        let! b = device.Ask([| 8uy |], 1)
        return a, b
    }
    let answered = answers |> Flow.run ()
    check "a device answers over one connection" (answered = Exit.Success([| 7uy |], [| 8uy |]) && connections = 1) $"{connections} connections"

    let silent =
        flow {
            let! fiber = Flow.fork (device.Ask([| 0uy |], 1))
            do! pause ()
            let! exit = Fiber.interrupt fiber
            let! left = Ref.get connection
            return exit, left
        }
        |> run

    check "a stopped question closes the connection" (interrupted (fst silent) && (snd silent).IsClosed) "it is still open"
    let after = device.Ask([| 9uy |], 1) |> Flow.run ()
    check "and the next one connects again" (after = Exit.Success [| 9uy |] && connections = 2) $"{connections} connections"

    check "the test clock example" (waitsBetweenAttempts () = [ "slept" ]) "no log entry"
    let clean = Ref.make false |> run

    let _, cleaned =
        stoppingStillCleansUp (fun begun -> hasBegun begun |> Flow.bind (fun () -> Flow.never) |> Flow.ensuring (Ref.set true clean)) clean
        |> run

    check "the interruption example" cleaned "the finalizer did not run"
    check "the device server is still up" (not server.IsFaulted) (string server.Exception)
    failures

[<EntryPoint>]
let main arguments =
    match arguments with
    | [| "--rules"; library |] ->
        printRules library
        0
    | _ -> checkExamples ()
