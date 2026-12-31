// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Loopback.Helpers`: the stages of a table of callers, and the clock a test moves.
module Fuaran.Route.Testing.Tests.HelperTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.Testing
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Testing.Tests.InProcess
open Fuaran.Transport

let private callers = [
    "Bearer ann",
    {
        Principal = "ann"
        Scope = "all"
        Admit = fun _ -> Admittance.Admitted
    }
    "Bearer bob",
    {
        Principal = "bob"
        Scope = "own"
        Admit =
            fun requirement ->
                if requirement = "orders.write" then
                    Admittance.NeedsApproval
                else
                    Admittance.Refused
    }
]

/// A row that has a requirement, and answers who called it.
let private servedFor (requirement: string) (timeMilliseconds: uint32) (handler: RowHandler<string, string, string>) =
    let kind =
        Kind.Contract {
            Methods = Set.singleton Method.Get
            Pattern = Result.defaultWith (failtestf "%A") (Pattern.read "/a")
        }

    let surface: Surface<string> = {
        Rows = [
            {
                Kind = kind
                Requirement = Requirement.Required requirement
                Limits = {
                    BodyBytes = 0UL
                    Flood = None
                    TimeMilliseconds = timeMilliseconds
                }
                Exposure = {
                    SchemaVersions = []
                    DevelopmentOnly = false
                }
            }
        ]
        ReservedPrefixes = []
    }

    Surface.validate RawRows.Refused surface
    |> Result.defaultWith (failtestf "%A")
    |> fun valid -> ServedSurface.bind valid [ RowBinding.create HandlerForm.Typed kind handler ]
    |> Result.defaultWith (failtestf "%A")

let private whoCalled: RowHandler<string, string, string> =
    fun admission _ ->
        async.Return(
            match admission.Caller with
            | Caller.Identified(principal, scope) -> Served.answerOf 200 $"{principal}, {scope}"
            | Caller.Anonymous -> Served.answerOf 200 "nobody"
        )

let tests =
    testList "Loopback.Helpers" [
        testCase "stages of a table answer for the callers in it, and for no other" (fun () ->
            let ask (requirement: string) (lines: string list) =
                let transport =
                    Loopback.transport
                        (Loopback.toHost "app.example")
                        (TestHost.create "app.example" (TestStages.ofTable callers))
                        (servedFor requirement 60000u whoCalled)

                let answer =
                    transport.Send(HttpRequest.get "/a" [ for line in lines -> "authorization", line ])
                    |> within

                answer.StatusCode, answer.Body

            Expect.equal (ask "orders.write" [ "Bearer ann" ]) (200, "ann, all") "admitted, with its scope"
            Expect.equal (ask "orders.write" [ "Bearer bob" ]) (202, "") "its own answer: approval"
            Expect.equal (ask "orders.read" [ "Bearer bob" ]) (403, "") "its own answer: refused"
            Expect.equal (ask "orders.write" []) (401, "") "nobody"
            Expect.equal (ask "orders.write" [ "Bearer eve" ]) (401, "") "a credential nobody has"
            Expect.equal (ask "orders.write" [ "bearer ann" ]) (401, "") "the whole line counts"
            Expect.equal (ask "orders.write" [ "Bearer ann"; "Bearer ann" ]) (401, "") "two lines name nobody"

            // A row that anyone may call takes a bad credential for nobody, and a stage says which it was.
            let identified (lines: string list) =
                (TestStages.ofTable callers).Identify {
                    Method = "GET"
                    Target = "/a"
                    Headers = [
                        for line in lines ->
                            {
                                Field = "Authorization"
                                Content = line
                            }
                    ]
                    UnannouncedBody = false
                }
                |> within

            Expect.equal (identified [ "Bearer bob" ]) (Identity.Identified "bob") "a caller in the table"
            Expect.equal (identified []) Identity.Anonymous "nothing was presented"
            Expect.equal (identified [ "Bearer eve" ]) Identity.Refused "what was presented is not good"
            Expect.equal (identified [ "Bearer ann"; "Bearer ann" ]) Identity.Refused "nor are two"

            for twice in
                [
                    [ callers.[0]; callers.[0] ]
                    [ callers.[0]; "Bearer ann2", snd callers.[0] ]
                ] do
                Expect.throwsT<ArgumentException>
                    (fun () -> TestStages.ofTable twice |> ignore)
                    "a table that says two things of one caller")

        testCase "a row's time is over when the test moves the clock past it" (fun () ->
            let time = ManualTime()
            let isRunning = Signal()

            let served =
                servedFor "orders.write" 5000u (fun _ _ -> async {
                    isRunning.Set()
                    return! Served.never
                })

            let host = {
                TestHost.create "app.example" (TestStages.ofTable callers) with
                    Time = time
            }

            let calling =
                (Loopback.transport (Loopback.toHost "app.example") host served)
                    .Send(HttpRequest.get "/a" [ "Authorization", "Bearer ann" ])
                |> Async.StartAsTask

            within (isRunning.Wait())
            Expect.equal time.Waiting 1 "the row's time is waited for"
            time.Advance(TimeSpan.FromMilliseconds 4999.)
            Expect.equal time.Waiting 1 "it is not over yet"
            time.Advance(TimeSpan.FromMilliseconds 1.)
            let answer = within (Async.AwaitTask calling)
            Expect.equal answer.StatusCode 503 "it is over")

        testCase "a replay record ends when the test moves the clock past its time" (fun () ->
            let start = DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero)
            let time = ManualTime start
            Expect.equal (time.GetUtcNow()) start "it starts where it was told to"
            let store = ReplayMemory<string>().Store

            let present option =
                Option.defaultWith (fun () -> failtest "none") option

            let id = {
                Scope = present (ReplayScope.ofCaller "ann")
                Key = present (ReplayKey.read "k-1")
            }

            let call = {
                Digest = ReplayDigest.compute "orders.add" [||]
                AttemptTime = TimeSpan.FromMinutes 1.
                WhileInFlight = ReplayInFlight.Refuse
                WhenOverdue = ReplayOverdue.RunAgain
            }

            let begin' () =
                store.Begin id call (time.GetUtcNow()) |> within

            match begin' () with
            | ReplayOutcome.Run attempt ->
                store.Complete id attempt "made" (TimeSpan.FromHours 1.) (time.GetUtcNow())
                |> within
                |> ignore
            | other -> failtestf "%A" other

            time.Advance(TimeSpan.FromMinutes 59.)
            Expect.equal (begin' ()) (ReplayOutcome.Reply "made") "within its time"
            time.Advance(TimeSpan.FromMinutes 1.)

            match begin' () with
            | ReplayOutcome.Run _ -> ()
            | other -> failtestf "after it: %A" other)

        testCase "a timer of the clock can be set again and stopped, and does not repeat" (fun () ->
            let time = ManualTime()
            let mutable came = 0
            let second = TimeSpan.FromSeconds 1.
            let count = TimerCallback(fun _ -> came <- came + 1)
            use timer = time.CreateTimer(count, null, second, Timeout.InfiniteTimeSpan)
            Expect.isTrue (timer.Change(second + second, Timeout.InfiniteTimeSpan)) "it is set again"
            time.Advance second
            Expect.equal came 0 "its first time counts no more"
            time.Advance second
            Expect.equal came 1 "its second does"
            time.Advance second
            Expect.equal came 1 "once"
            Expect.isTrue (timer.Change(second, Timeout.InfiniteTimeSpan)) "it can be used again"
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan) |> ignore
            Expect.equal time.Waiting 0 "and stopped"

            Expect.throwsT<NotSupportedException>
                (fun () -> time.CreateTimer(count, null, second, second) |> ignore)
                "one that repeats is refused, and not run once"

            let delay = Task.Delay(second, time)
            Expect.isFalse delay.IsCompleted "a delay of the system goes by it"
            time.Advance second
            within (Async.AwaitTask delay))
    ]
