# Axial.Guardrails

Checked against Axial.Guardrails 0.19.0. Guardrails point at the Axial operation to use instead; the finding's text names it. They guide: an unverified hint never fails a build.

## Fast and Full

| | Fast (default) | Full |
| --- | --- | --- |
| Run with | `dotnet build` | `dotnet build -p:AxialGuardrailsMode=Full` (case matters), or `axial check --full` |
| Sees | Syntax, changed files | Types, every file |
| Rules | 001, 003, 004, 006 (a literal `%A` only), 009, 013, 014 | All of them |
| Result | Info marked `fast/unverified` | Errors for blocking rules |

`axial check --full` also requires a reviewed policy, and turns `swallowed-exn` and awaited-delay findings that have no note into errors. In a new repository it fails until a human has approved the policy once; until then use the build.

To see that the rules are live, add a file that calls `System.IO.File.Exists "x"`, build with Full, expect AXG001, and delete the file.

## The rules

| Code | Name | Reports | Do instead |
| --- | --- | --- | --- |
| AXG001 | `raw-effect` | Clock, files, environment, `TimeZoneInfo.Local`, console, process, random, GUID, `new HttpClient`, sockets and pipes, blocking waits (`.Result`, `.Wait()`) | The Axial operation or service it names |
| AXG002 | `stale-allow` | An allowance or note that is malformed or covers nothing | Delete or correct it |
| AXG003 | `raise-in-flow` | `raise`, `failwith` in `flow { }` | `Flow.fail`, or `Flow.die` for a bug |
| AXG004 | `shared-fixture` | A module-level value in an xUnit module | A function that builds it |
| AXG005 | `dropped-cancel` | `fun _ -> task` where a token was given | Pass the token on |
| AXG006 | `reflection-format` | `%A`, `printf`, a `$"{x}"` hole that is not a string, and `string x` for a union or record without its own `ToString` | Override `ToString`; write `{x.ToString()}` or `{string x}` |
| AXG007 | `fiber-resource` | A fork that returns a resource its own scope releases | `Flow.forkResource`, or `and!` |
| AXG008 | `escaped-scope` | A queue, hub or cache returned from the run that owns it | Use it inside the flow, or build it in a `Layer` |
| AXG009 | `raw-concurrency` | `Task.Run`, threads, `TaskCompletionSource`, `CancellationTokenSource` and similar | The table in SKILL.md |
| AXG010 | `swallowed-exn` | A catch-all that ignores the exception | Catch the type you expect |
| AXG011 | `cancel-none` | `CancellationToken.None` | Use the token you were given; if the work must finish, `Flow.onExit` or `Flow.ensuring` |
| AXG012 | `dropped-work` | A task or fiber thrown away with `ignore` or `_` | Await it, join it, or `Flow.forkDetached` |
| AXG013 | `guessed-wait` | Waiting for time to pass and hoping | Wait for the fact, or move the test clock |
| AXG014 | `task-surface` | A signature that exposes `Task` (Info; never fails) | Expose a `Flow` |

## When the raw call is right

Take the first that fits.

1. **Use Axial.** Most findings end here.
2. **Claim a capability** for a file whose whole job is to implement it, or to test it against the real thing. Keep the file small:

   ```xml
   <Compile Include="Live/SerialPort.fs" AxialCapability="concurrency" />
   ```

   Built in: `clock`, `blocking`, `processors`, `concurrency`, `secure-random`, `environment`, `random`, `guid`, `timezone`, `console`, `filesystem`, `process`, `http`, `websocket`, `network`. Separate several with `;`.
3. **Allow one call**, on its line or the line before. `gap` names what Axial lacks; `why` says why the raw call is deliberate:

   ```fsharp
   let computerName () = System.Environment.MachineName // axial-allow-raw-effect: shown in the diagnostics report (gap: machine-name)
   ```

   `raw-effect` and `raw-concurrency` need `(gap: ...)` or `(why: ...)`. `raise-in-flow`, `shared-fixture`, `dropped-cancel`, `reflection-format`, `fiber-resource` and `escaped-scope` take `// axial-allow-<name>: reason`. `cancel-none` and `dropped-work` take none.
4. **Note** a `swallowed-exn`, awaited-delay or `task-surface` finding you have judged right: `// axial-note swallowed-exn: reason`, as the first line inside the handler. The finding stays visible.

Every claim, allowance and note is a loosening that policy review lists. Report the ones you added. Do not move a project to the `host` role, list it under `[exemptions]`, or lower a severity to make a finding go away.

## The policy

`axial init --ci github` creates `Axial.Guardrails.toml` (roles), `Axial.Guardrails.baseline` (findings accepted when adopting) and `Axial.Guardrails.lock` (what a human has reviewed). Commit them.

- Roles are set per project in the toml. `domain` is strict; `host` may make raw effect calls; `test` runs a smaller set and only warns about raw effects.
- A change that loosens the policy makes builds warn until it is reviewed. The warning is expected: leave it.
- `axial policy review` shows what is waiting; the first one in a repository needs `--since <commit>`. You may run it and pass on what it says. Only a human runs `axial policy approve`, which writes the lock.
