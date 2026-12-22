namespace MyApp.UI

open System
open System.Diagnostics
open System.Diagnostics.CodeAnalysis
open System.Reflection
open Avalonia
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Markup.Xaml
open MyApp

module private ShutdownRequest =
    // Avalonia 12.1 keeps this startup-phase signal internal. A running window uses its public CloseReason instead.
    [<DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties ||| DynamicallyAccessedMemberTypes.NonPublicProperties, typeof<ShutdownRequestedEventArgs>)>]
    let classify (args: ShutdownRequestedEventArgs) =
        try
            let property =
                typeof<ShutdownRequestedEventArgs>.GetProperty(
                    "IsOSShutdown",
                    BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)

            if isNull property then
                Error(MissingMemberException(typeof<ShutdownRequestedEventArgs>.FullName, "IsOSShutdown") :> exn)
            else
                match property.GetValue(args) with
                | :? bool as isOsShutdown -> Ok isOsShutdown
                | value ->
                    let actual = if isNull value then "null" else value.GetType().FullName
                    Error(InvalidCastException($"ShutdownRequestedEventArgs.IsOSShutdown returned {actual}, not Boolean.") :> exn)
        with error ->
            Error error

[<RequireQualifiedAccess>]
module DesktopHost =
    let start (desktop: IClassicDesktopStyleApplicationLifetime) =
        let reportError (error: exn) = Trace.TraceError(error.ToString())
        let stop (runtime: Runtime) = runtime.Stop()

        let lifecycle =
            DesktopLifecycle<Runtime>(
                desktop,
                (fun () -> StartupOperation.create (Runtime.live Shell.postToDispatcher) stop),
                stop,
                (fun runtime ->
                    let env = runtime.Env
                    let createdWindow, connection =
                        Shell.create runtime (Shell.folder env (if isNull desktop.Args then [||] else desktop.Args))
                    createdWindow, (connection :> IDisposable)),
                Shell.postToDispatcher,
                reportError,
                (fun exitCode -> desktop.Shutdown exitCode),
                (fun timeout -> Async.Sleep(max 1 (int timeout.TotalMilliseconds))),
                TimeSpan.FromSeconds 5.0,
                ShutdownRequest.classify)

        lifecycle.Start()
        lifecycle

type App() =
    inherit Application()

    override this.Initialize() = AvaloniaXamlLoader.Load this

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop -> DesktopHost.start desktop |> ignore
        | _ -> ()

        base.OnFrameworkInitializationCompleted()
