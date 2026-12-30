// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Replay`: what acts on one record in turn cannot say. Begins that come together, a store that is not
/// atomic, inputs at the edge of what a host can hold, and what the memory store removes.
module Fuaran.Route.Tests.ReplayTests

open System
open System.Threading
open Expecto
open Fuaran.Route
open Fuaran.Route.Tests.ReplayActs

let private noon = DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)

let private call: ReplayCall = {
    Digest = ReplayDigest.compute "orders.place" "{}"B
    WhileInFlight = ReplayInFlight.Refuse
    AttemptTime = TimeSpan.FromMinutes 1.
    WhenOverdue = ReplayOverdue.RunAgain
}

let private threads = 8
let private rounds = 2000

/// How many of the threads are told to run in each round. All begin one call under one key, a new key each round, and
/// a barrier releases them together.
let private runsPerRound (store: ReplayStore<string>) (rounds: int) : int list =
    let runs: int[] = Array.zeroCreate rounds
    use together = new Barrier(threads)

    let workers = [
        for _ in 1..threads ->
            Thread(fun () ->
                for round in 0 .. rounds - 1 do
                    let id = idOf "ann" (sprintf "k-%d" round)
                    together.SignalAndWait()

                    match store.Begin id call noon |> Async.RunSynchronously with
                    | ReplayOutcome.Run _ -> Interlocked.Increment(&runs.[round]) |> ignore
                    | _ -> ())
    ]

    for worker in workers do
        worker.Start()

    for worker in workers do
        worker.Join()

    List.ofArray runs

/// A store whose begin is two acts: it reads the record, waits until every other begin has read too, and writes.
let private readingAndThenWriting () : ReplayStore<string> =
    let records =
        Collections.Concurrent.ConcurrentDictionary<ReplayId, ReplayRecord<string>>()

    let everyoneHasRead = new Barrier(threads)

    {
        ReplayMemory().Store with
            Begin =
                fun id call now -> async {
                    let found =
                        match records.TryGetValue id with
                        | true, record -> Some record
                        | _ -> None

                    everyoneHasRead.SignalAndWait()
                    let left, outcome = Replay.onBegin call (ReplayAttempt.create ()) now found
                    left |> Option.iter (fun record -> records.[id] <- record)
                    return outcome
                }
    }

let private begin' (store: ReplayStore<string>) key now =
    store.Begin (idOf "ann" key) call now |> Async.RunSynchronously

let tests =
    testList "Replay" [
        testCase
            (sprintf "of %d begins that come together, exactly one is told to run, in each of %d rounds" threads rounds)
            (fun () ->
                let runs = runsPerRound (ReplayMemory().Store) rounds
                Expect.hasLength runs rounds "every round was run"
                Expect.equal (List.countBy id runs) [ 1, rounds ] "how many were told to run, over the rounds")

        testCase "a store that reads and then writes tells every begin to run" (fun () ->
            let runs = runsPerRound (readingAndThenWriting ()) 20

            Expect.equal
                (List.countBy id runs)
                [ threads, 20 ]
                "the test above can fail, and this is what such a store loses")

        testCase "an attempt is not given again after it was abandoned or its record was removed" (fun () ->
            let store = ReplayMemory().Store

            let attempts = [
                for minute in 0..200 do
                    match begin' store "k" (noon.AddMinutes(float minute)) with
                    | ReplayOutcome.Run attempt ->
                        if minute % 2 = 0 then
                            store.Abandon (idOf "ann" "k") attempt (noon.AddMinutes(float minute))
                            |> Async.RunSynchronously
                            |> ignore

                        attempt
                    | outcome -> failtestf "%A" outcome
            ]

            Expect.hasLength (List.distinct attempts) 201 "every one is another"

            // One computation, run twice: the record of the first run has ended at once.
            let again =
                store.Begin
                    (idOf "ann" "again")
                    {
                        call with
                            AttemptTime = TimeSpan.Zero
                    }
                    noon

            Expect.notEqual (Async.RunSynchronously again) (Async.RunSynchronously again) "two runs, two attempts")

        testCase "a null, an empty and a blank text are no key and no scope, and are not raised" (fun () ->
            Expect.isNone (ReplayKey.read null) "a null key"
            Expect.isNone (ReplayKey.read "") "an empty key"
            Expect.isNone (ReplayScope.ofCaller null) "a null scope"
            Expect.isNone (ReplayScope.ofCaller "") "an empty scope"
            Expect.isNone (ReplayScope.ofCaller " \t\n") "a blank scope"
            Expect.isNone (ReplayDigest.read null) "a null digest"
            Expect.isNone (ReplayDigest.read (call.Digest.Text.ToUpperInvariant())) "a digest in another spelling"
            Expect.equal (ReplayDigest.compute null null) (ReplayDigest.compute "" [||]) "a null is read as empty"

            // A value nobody read: the language allows it, and a store does not raise on it.
            let nobody = Unchecked.defaultof<ReplayId>
            let store = ReplayMemory().Store

            let begun () =
                store.Begin nobody call noon |> Async.RunSynchronously

            Expect.isTrue (begun ()).IsRun "an id of nothing"
            Expect.equal (begun ()) ReplayOutcome.InFlight "and it is one id")

        testCase "a digest is taken over units, half of a surrogate pair among them" (fun () ->
            // Not written as literals, because the compiler writes U+FFFD for half of a pair.
            let half (unit: int) =
                (ReplayDigest.compute (string (char unit)) [||]).Text

            Expect.equal
                (half 0xD800)
                "a8f3fff292c45c02832ca578c5406910c9793320887ef43c0e13760c7393545c"
                "the first half"

            Expect.equal
                (half 0xD801)
                "b599d80e1c227557bfc2657f3ee90c84b85f5f25159a16d19e048cf7d20ee7dc"
                "another first half is another call")

        testCase "no instant and no duration is raised on" (fun () ->
            let instants = [
                DateTimeOffset.MinValue
                noon
                DateTimeOffset.MaxValue
                // Later than the last instant by its own clock, and not by UTC.
                DateTimeOffset(DateTime.MaxValue.AddHours -13., TimeSpan.FromHours 14.)
                DateTimeOffset(DateTime.MinValue.AddHours 13., TimeSpan.FromHours -14.)
            ]

            let durations = [ TimeSpan.MinValue; TimeSpan.Zero; TimeSpan.FromDays 1.; TimeSpan.MaxValue ]

            for now in instants do
                for attemptTime in durations do
                    for keepFor in durations do
                        let call = {
                            call with
                                AttemptTime = attemptTime
                                WhenOverdue = ReplayOverdue.OutcomeUnknown keepFor
                        }

                        match Replay.onBegin call (attempt 1) now None with
                        | Some(ReplayRecord.InFlight(_, _, deadline, ends) as record), ReplayOutcome.Run _ ->
                            Expect.isTrue (now <= deadline && deadline <= ends) "no end comes before the begin"

                            for later in instants do
                                let found = Some record
                                Replay.onBegin call (attempt 2) later found |> ignore
                                Replay.onAbandon (attempt 1) later found |> ignore

                                match Replay.onComplete (attempt 1) "reply" keepFor later found with
                                | Some(ReplayRecord.Stored(ends = ends)), ReplayHold.Held ->
                                    Expect.isTrue (later <= ends) "nor before the complete"
                                | left, hold ->
                                    Expect.equal (left, hold) (found, ReplayHold.NotHeld) "or nothing changed"
                        | other -> failtestf "%A" other)

        testCase "a store in memory removes the records that have ended, and no others" (fun () ->
            let memory = ReplayMemory<string>()

            let kept () =
                memory.Store.Begin
                    (idOf "ann" "kept")
                    {
                        call with
                            AttemptTime = TimeSpan.FromDays 1.
                    }
                    noon
                |> Async.RunSynchronously

            Expect.isTrue (kept ()).IsRun "a record that ends in a day"
            let mutable most = 0

            // A minute's worth of calls is live at any time, and that is 600.
            for tenth in 1..60_000 do
                begin' memory.Store (sprintf "k-%d" tenth) (noon.AddMilliseconds(100. * float tenth))
                |> ignore

                most <- max most memory.Count

            Expect.isLessThan most 1300 "about twice the most that were live at once"
            Expect.equal (kept ()) ReplayOutcome.InFlight "it is still there")

        testCase "a store in memory has no limit on the records that have not ended" (fun () ->
            let memory = ReplayMemory<string>()

            for number in 1..10_000 do
                begin' memory.Store (sprintf "k-%d" number) noon |> ignore

            Expect.equal memory.Count 10_000 "each is kept")
    ]
