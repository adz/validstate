/// Runs the examples about stopping and cleanup from skills/validstate-axial, so that what the skill says about them
/// stays true. check-skills.py compiles this after the skills' own code.
module Skills.Checks

open System
open Axial
open Axial.Network
open Axial.State
open Skills.validstate_axial_reference
open Skills.validstate_axial_SKILL // last: both documents declare the same helper types, and most checks use these

type Net = {
    Network: INetwork
} with

    interface IHasNetwork with
        member this.Network = this.Network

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
    let rec echo (connection: Connection) : Flow<Net, NetworkError, unit> =
        flow {
            match! Network.receiveExactly 1 connection with
            | None -> ()
            | Some bytes ->
                if bytes[0] <> 0uy then do! Network.send bytes connection
                return! echo connection
        }

    let answered, stopped, afterwards, again =
        flow {
            let! listener = Network.listen (Network.tcp "127.0.0.1" 0)
            let! _ = listener |> Network.serve 5 (echo >> Flow.recover (fun _ -> Flow.succeed ())) |> Flow.fork

            let! port =
                match listener.Endpoint with
                | Endpoint.Tcp(_, port) -> Flow.succeed port
                | Endpoint.Local _ -> Flow.fail (NetworkError.ListenFailed(listener.Endpoint, "not a TCP port"))

            let ask (device: Device) value = device.Ask([| value |], 1) |> Flow.localEnv ignore |> Flow.exit
            let! device = connectDevice "127.0.0.1" port |> Flow.mapError (fun _ -> NetworkError.NotText)
            let! first = ask device 7uy
            let! second = ask device 8uy
            let! fiber = Flow.fork (device.Ask([| 0uy |], 1) |> Flow.localEnv ignore)
            do! pause ()
            let! stopped = Fiber.interrupt fiber
            let! afterwards = ask device 9uy
            let! next = connectDevice "127.0.0.1" port |> Flow.mapError (fun _ -> NetworkError.NotText)
            let! again = ask next 9uy
            return (first, second), stopped, afterwards, again
        }
        |> Flow.scoped
        |> Flow.run { Network = Network.live }
        |> Exit.getOrThrow

    check "a device answers over one connection" (answered = (Exit.Success [| 7uy |], Exit.Success [| 8uy |])) (string answered)
    check "a stopped question stays stopped" (interrupted stopped) (string stopped)

    check
        "and closes the connection"
        (match afterwards with Exit.Failure(Cause.Fail(Skills.validstate_axial_reference.ConnectionLost _)) -> true | _ -> false)
        (string afterwards)

    check "a new connection answers" (again = Exit.Success [| 9uy |]) (string again)

    check "the test clock example" (waitsBetweenAttempts () = [ "slept" ]) "no log entry"
    let clean = Ref.make false |> run

    let _, cleaned =
        stoppingStillCleansUp (fun begun -> hasBegun begun |> Flow.bind (fun () -> Flow.never) |> Flow.ensuring (Ref.set true clean)) clean
        |> run

    check "the interruption example" cleaned "the finalizer did not run"
    failures

[<EntryPoint>]
let main arguments =
    match arguments with
    | [| "--rules"; library |] ->
        printRules library
        0
    | _ -> checkExamples ()
