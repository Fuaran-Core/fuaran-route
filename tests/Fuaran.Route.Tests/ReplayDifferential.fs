// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Proofs.Replay`: the oracle extracted from `proofs/ReplayModel.fst` and the shipped library make the
/// same change to a replay record and give the same answer, and the memory store answers as the oracle does, over the
/// corpus and over drawn acts. The transition and the store are passed in, so the same comparisons are also run
/// against copies with a mistake in them, which must fail.
module Fuaran.Route.Tests.ReplayDifferential

open System
open System.Security.Cryptography
open Expecto
open Fuaran.Route
open Fuaran.Route.Tests.Differential
open Fuaran.Route.Tests.ReplayActs

(* ---- the library's values in the model's terms ---- *)

let private toOption (value: 'a option) : RouteModel.opt<'a> =
    match value with
    | Some value -> RouteModel.OSome value
    | None -> RouteModel.ONone

let private toInstant (instant: DateTimeOffset) = bigint instant.UtcTicks

let private toAttempt (ReplayAttempt id) = bigint (id.ToByteArray())

/// Kept, because a few digests are asked for a million times.
let private toDigest: ReplayDigest -> RouteModel.text =
    let known =
        Collections.Concurrent.ConcurrentDictionary<ReplayDigest, RouteModel.text>()

    fun digest -> known.GetOrAdd(digest, (fun (digest: ReplayDigest) -> toText digest.Text))

let private toRecord (record: ReplayRecord<string>) : ReplayModel.replay_record<string> =
    match record with
    | ReplayRecord.InFlight(digest, attempt, deadline, ends) ->
        ReplayModel.InFlight(toDigest digest, toAttempt attempt, toInstant deadline, toInstant ends)
    | ReplayRecord.Stored(digest, reply, ends) -> ReplayModel.Stored(toDigest digest, reply, toInstant ends)

let private toCall (call: ReplayCall) : ReplayModel.replay_call = {
    digest = toDigest call.Digest
    meanwhile =
        match call.WhileInFlight with
        | ReplayInFlight.Wait -> ReplayModel.BWait
        | ReplayInFlight.Refuse -> ReplayModel.BRefuse
    attempt_time = bigint call.AttemptTime.Ticks
    overdue =
        match call.WhenOverdue with
        | ReplayOverdue.RunAgain -> ReplayModel.URunAgain
        | ReplayOverdue.OutcomeUnknown keepFor -> ReplayModel.UUnknown(bigint keepFor.Ticks)
}

(* ---- the oracle ---- *)

/// What the oracle leaves and answers. An attempt it tells to run is the one it was given.
let private expected (act: Act) (now: DateTimeOffset) (found: RouteModel.opt<ReplayModel.replay_record<string>>) =
    let now = toInstant now

    let hold (step: ReplayModel.step<string, bool>) =
        step.next, Answer.Hold(if step.says then ReplayHold.Held else ReplayHold.NotHeld)

    match act with
    | Act.Begin(number, call) ->
        let step = ReplayModel.on_begin (toCall call) (toAttempt (attempt number)) now found

        step.next,
        Answer.Begun(
            match step.says with
            | ReplayModel.ORun given when given = toAttempt (attempt number) -> ReplayOutcome.Run(attempt number)
            | ReplayModel.ORun given -> failtestf "the oracle ran an attempt it was not given: %A" given
            | ReplayModel.OReply reply -> ReplayOutcome.Reply reply
            | ReplayModel.OWait -> ReplayOutcome.Wait
            | ReplayModel.OInFlight -> ReplayOutcome.InFlight
            | ReplayModel.OUnknown -> ReplayOutcome.OutcomeUnknown
            | ReplayModel.OOtherCall -> ReplayOutcome.OtherCall
        )
    | Act.Complete(number, reply, keepFor) ->
        hold (ReplayModel.on_complete (toAttempt (attempt number)) reply (bigint keepFor.Ticks) now found)
    | Act.Abandon number -> hold (ReplayModel.on_abandon (toAttempt (attempt number)) now found)

/// What the oracle answers to acts under many ids, from nothing kept.
let private expectedOver (acts: Placed list) : Answer list =
    (Map.empty, acts)
    ||> List.mapFold (fun records placed ->
        let id = placed.Id.Scope.Text, placed.Id.Key.Text
        let found = Map.tryFind id records |> Option.defaultValue RouteModel.ONone
        let left, answer = expected placed.Act placed.Now found
        answer, Map.add id left records)
    |> fst

(* ---- what was reached ---- *)

/// What a record is at an instant, in the words the tally counts by. It is read off the fields, and by none of the
/// library's functions.
let private stateAt (now: DateTimeOffset) (found: ReplayRecord<string> option) =
    match found with
    | None -> "nothing kept"
    | Some(ReplayRecord.InFlight(ends = ends)) when now >= ends -> "an attempt that has ended"
    | Some(ReplayRecord.Stored(ends = ends)) when now >= ends -> "a reply that has ended"
    | Some(ReplayRecord.InFlight(deadline = deadline)) when now >= deadline -> "an unknown outcome"
    | Some(ReplayRecord.InFlight _) -> "an attempt in flight"
    | Some(ReplayRecord.Stored _) -> "a reply"

let private digestOf (record: ReplayRecord<string>) =
    match record with
    | ReplayRecord.InFlight(digest = digest)
    | ReplayRecord.Stored(digest = digest) -> digest

let private instantsOf (record: ReplayRecord<string>) =
    match record with
    | ReplayRecord.InFlight(_, _, deadline, ends) -> [ deadline; ends ]
    | ReplayRecord.Stored(ends = ends) -> [ ends ]

let private tallyAnswer (tally: Tally) (answer: Answer) =
    match answer with
    | Answer.Begun outcome -> reach tally ("answered: " + DecisionDifferential.caseOf outcome)
    | Answer.Hold hold -> reach tally ("answered: " + DecisionDifferential.caseOf hold)

let private tallyAct (tally: Tally) (act: Act) (now: DateTimeOffset) (found: ReplayRecord<string> option) answer =
    let state = stateAt now found

    let owner number =
        match found with
        | Some(ReplayRecord.InFlight(attempt = holder)) when holder = attempt number -> "its own"
        | Some(ReplayRecord.InFlight _) -> "another's"
        | _ -> "no attempt's"

    match act with
    | Act.Begin(_, call) ->
        let digest =
            match found with
            | Some record when digestOf record <> call.Digest -> "another digest"
            | _ -> "the digest"

        reach tally (sprintf "begin with %s over %s" digest state)
    | Act.Complete(number, _, _) -> reach tally (sprintf "complete by %s record over %s" (owner number) state)
    | Act.Abandon number -> reach tally (sprintf "abandon by %s record over %s" (owner number) state)

    tallyAnswer tally answer

    if found |> Option.exists (instantsOf >> List.contains now) then
        reach tally "at a deadline or an end exactly"

(* ---- the comparisons ---- *)

/// Where the transition and the oracle disagree over one act.
let private overOne (transition: Transition) (tally: Tally) (act: Act) now (found: ReplayRecord<string> option) =
    let left, answer = apply transition act now found
    let model = expected act now (toOption (Option.map toRecord found))
    tallyAct tally act now found (snd model)

    if left |> Option.exists (instantsOf >> List.contains DateTimeOffset.MaxValue) then
        reach tally "an end at the last instant there is"

    [
        if (toOption (Option.map toRecord left), answer) <> model then
            sprintf "%A at %O over %A: library %A, oracle %A" act now found (left, answer) model
    ]

/// Where a store and the oracle disagree over acts under many ids.
let private overActs (store: ReplayStore<string>) (tally: Tally) (acts: Placed list) =
    let found, answers = overStore store acts, expectedOver acts

    List.iter (tallyAnswer tally) answers

    [
        if found <> answers then
            let at =
                List.zip found answers
                |> List.findIndex (fun (found, answer) -> found <> answer)

            sprintf "act %d of %A: store %A, oracle %A" at acts found answers
    ]

(* ---- acts, drawn ---- *)

let private digests = [ ReplayDigest.compute "a" [||]; ReplayDigest.compute "b" [||] ]

let private origin = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

let private ticks (rng: Random) (most: int) =
    TimeSpan.FromTicks(int64 (rng.Next(-1, most)))

let private duration (rng: Random) =
    if Draw.onceIn rng 40 then
        Draw.oneOf rng [ TimeSpan.MaxValue; TimeSpan.MinValue ]
    else
        ticks rng 6

let private act (rng: Random) (number: int) (earlier: unit -> int) : Act =
    match rng.Next 7 with
    | 0
    | 1 -> Act.Complete(earlier (), sprintf "reply %d" (rng.Next 100), duration rng)
    | 2 -> Act.Abandon(earlier ())
    | _ ->
        Act.Begin(
            number,
            {
                Digest = Draw.oneOf rng (digests.Head :: digests)
                WhileInFlight = Draw.oneOf rng [ ReplayInFlight.Wait; ReplayInFlight.Refuse ]
                AttemptTime = duration rng
                WhenOverdue =
                    if Draw.onceIn rng 2 then
                        ReplayOverdue.RunAgain
                    else
                        ReplayOverdue.OutcomeUnknown(duration rng)
            }
        )

/// A record no list of acts need leave, and an act on it: the instants lie close together, and now and then at the
/// first and the last there are.
let private actOnAnyRecord (rng: Random) : Act * DateTimeOffset * ReplayRecord<string> option =
    let origin =
        if Draw.onceIn rng 20 then
            Draw.oneOf rng [ DateTimeOffset.MinValue; DateTimeOffset.MaxValue.AddTicks -4L ]
        else
            origin

    let instant () = origin.AddTicks(int64 (rng.Next 5))
    let digest = Draw.oneOf rng digests

    let found =
        match rng.Next 5 with
        | 0 -> None
        | 1
        | 2 -> Some(ReplayRecord.Stored(digest, "kept", instant ()))
        | _ -> Some(ReplayRecord.InFlight(digest, attempt (rng.Next 2), instant (), instant ()))

    act rng (rng.Next 2) (fun () -> rng.Next 2), instant (), found

/// Acts under two ids at instants that do not decrease. An act names an attempt begun not long before, so that late
/// ones are common. The two ids share a key, or are one text when scope and key are joined.
let private acts (rng: Random) : Placed list =
    let ids =
        Draw.oneOf rng [ [ idOf "ann" "k"; idOf "bob" "k" ]; [ idOf "a" "bc"; idOf "ab" "c" ] ]

    let mutable now = origin

    [
        for number in 1..60 do
            now <- now + TimeSpan.FromTicks(int64 (max 0 (rng.Next(-1, 3))))

            {
                Id = Draw.oneOf rng ids
                Now = now
                Act = act rng number (fun () -> max 0 (number - 1 - rng.Next 8))
            }
    ]

let private recordsPerSeed = 20000
let private listsPerSeed = 500

/// Where the transition and the oracle disagree along acts on one record, each on what the last one left.
let private overList (transition: Transition) (tally: Tally) (acts: Placed list) : string list =
    (None, acts)
    ||> List.mapFold (fun found placed ->
        overOne transition tally placed.Act placed.Now found, fst (apply transition placed.Act placed.Now found))
    |> fst
    |> List.concat

/// The disagreements over what is drawn. They are looked for as they are asked for, so a copy with a mistake costs no
/// more than its first.
let private transitionOverDrawn (transition: Transition) (tally: Tally) (seed: int) : string seq = seq {
    let rng = Random seed

    for _ in 1..recordsPerSeed do
        yield! actOnAnyRecord rng |||> overOne transition tally

    for _ in 1..listsPerSeed do
        yield! overList transition tally (acts rng)
}

let private storeOverDrawn (store: unit -> ReplayStore<string>) (tally: Tally) (seed: int) : string seq = seq {
    let rng = Random seed

    for _ in 1..listsPerSeed do
        yield! overActs (store ()) tally (acts rng)
}

let private memory () : ReplayStore<string> = ReplayMemory().Store

let private everyAnswer = [
    for answers in [ typeof<ReplayOutcome<string>>; typeof<ReplayHold> ] do
        for case in Microsoft.FSharp.Reflection.FSharpType.GetUnionCases answers do
            "answered: " + case.Name
]

let private mustReach = [
    for state in
        [
            "an attempt that has ended"
            "a reply that has ended"
            "an unknown outcome"
            "an attempt in flight"
            "a reply"
        ] do
        for digest in [ "the digest"; "another digest" ] do
            sprintf "begin with %s over %s" digest state, 200

    "begin with the digest over nothing kept", 200

    for act in [ "complete"; "abandon" ] do
        for state in [ "an attempt that has ended"; "an unknown outcome"; "an attempt in flight" ] do
            for owner in [ "its own"; "another's" ] do
                sprintf "%s by %s record over %s" act owner state, 100

        for state in [ "nothing kept"; "a reply"; "a reply that has ended" ] do
            sprintf "%s by no attempt's record over %s" act state, 100

    for answer in everyAnswer do
        answer, 1000

    "at a deadline or an end exactly", 1000
    "an end at the last instant there is", 100
]

(* ---- copies with a mistake, each one the comparison must see ---- *)

/// The transition with one mistake in it.
let private mistakenTransitions: (string * Transition) list =
    let whoeverHoldsIt attempt found =
        match found with
        | Some(ReplayRecord.InFlight(attempt = holder)) -> holder
        | _ -> attempt

    [
        "that stores the reply of an attempt that was overtaken",
        {
            shipped with
                OnComplete =
                    fun attempt reply keepFor now found ->
                        Replay.onComplete (whoeverHoldsIt attempt found) reply keepFor now found
        }
        "that lets an attempt that was overtaken clear the record",
        {
            shipped with
                OnAbandon = fun attempt now found -> Replay.onAbandon (whoeverHoldsIt attempt found) now found
        }
        "that tells another call to wait",
        {
            shipped with
                OnBegin =
                    fun call attempt now found ->
                        match found with
                        | Some(ReplayRecord.InFlight(digest = digest)) ->
                            Replay.onBegin { call with Digest = digest } attempt now found
                        | _ -> Replay.onBegin call attempt now found
        }
        "that ends a record one tick late",
        {
            shipped with
                OnBegin =
                    fun call attempt now found ->
                        if now > DateTimeOffset.MinValue && found.IsSome then
                            Replay.onBegin call attempt (now.AddTicks -1L) found
                        else
                            Replay.onBegin call attempt now found
        }
    ]

/// The memory store with one mistake round it.
let private mistakenStores: (string * (unit -> ReplayStore<string>)) list =
    let under (rename: ReplayId -> ReplayId) () : ReplayStore<string> =
        let store = memory ()

        {
            Begin = rename >> store.Begin
            Complete = rename >> store.Complete
            Abandon = rename >> store.Abandon
        }

    [
        "that joins the scope and the key", under (fun id -> idOf "one" (id.Scope.Text + id.Key.Text))
        "that forgets whose the key is",
        under (fun id -> {
            id with
                Scope = (idOf "one" "k").Scope
        })
        "that abandons what it should complete",
        fun () ->
            let store = memory ()

            {
                store with
                    Complete = fun id attempt _ _ now -> store.Abandon id attempt now
            }
    ]

(* ---- the texts ---- *)

let private overTexts (rng: Random) = [
    for _ in 1..3000 do
        let text =
            String [|
                for _ in 1 .. Draw.oneOf rng [ 0; 1; 2; 5; 255; 256; 257 ] ->
                    if Draw.onceIn rng 300 then
                        char (rng.Next 0x250)
                    else
                        Draw.oneOf rng [ 'a'; 'Z'; '0'; '9'; '-'; '.'; '_'; '~' ]
            |]

        if (ReplayKey.read text).IsSome <> ReplayModel.is_replay_key (toText text) then
            sprintf "whether %A is a key" text

        let blank = String [| for _ in 1 .. rng.Next 4 -> char (rng.Next(0x1c, 0x23)) |]

        if
            (ReplayScope.ofCaller blank).IsSome
            <> ReplayModel.is_replay_scope (toText blank)
        then
            sprintf "whether %A names a caller" blank

        // Any unit at all, half of a surrogate pair among them.
        let called = String [| for _ in 1 .. rng.Next 4 -> char (rng.Next 0x10000) |]
        let arguments = Array.zeroCreate (Draw.oneOf rng [ 0; 1; 7; 300 ])
        rng.NextBytes arguments

        let input = [|
            for unit in ReplayModel.digest_input (toText called) [ for b in arguments -> bigint (int b) ] -> byte unit
        |]

        if
            (ReplayDigest.compute called arguments).Text
            <> Convert.ToHexStringLower(SHA256.HashData input)
        then
            sprintf "the digest of %A and %A" called arguments
]

let tests =
    testList "Proofs.Replay" [
        testCase "the oracle, the library and the memory store agree on every vector of the corpus" (fun () ->
            for vector in Corpus.replays.Value do
                let acts, answers = List.unzip vector.Acts
                Expect.equal (expectedOver acts) answers vector.Name

                for id in acts |> List.map _.Id |> List.distinct do
                    none (overList shipped (Tally()) (acts |> List.filter (fun placed -> placed.Id = id)))

                none (overActs (memory ()) (Tally()) acts))

        for seed in seeds do
            testCase (sprintf "the oracle and the library agree over drawn records and acts, seed %d" seed) (fun () ->
                none (List.ofSeq (transitionOverDrawn shipped (Tally()) seed)))

            testCase (sprintf "the oracle and the memory store agree over drawn acts, seed %d" seed) (fun () ->
                none (List.ofSeq (storeOverDrawn memory (Tally()) seed)))

        testCase "the oracle and the library agree on what is a key, on what names a caller and on digests" (fun () ->
            none (overTexts (Random seeds.Head)))

        testCase "the drawn acts reach every case worth reaching" (fun () ->
            let tally = Tally()

            for seed in seeds do
                none (List.ofSeq (transitionOverDrawn shipped tally seed))

            for what, least in mustReach do
                Expect.isGreaterThanOrEqual (tally.TryGetValue what |> snd) least what)

        testCase "the acts drawn for a store reach every answer" (fun () ->
            let tally = Tally()

            for seed in seeds do
                none (List.ofSeq (storeOverDrawn memory tally seed))

            for answer in everyAnswer do
                Expect.isGreaterThanOrEqual (tally.TryGetValue answer |> snd) 300 answer)

        for mistake, transition in mistakenTransitions do
            testCase (sprintf "a library %s fails the comparison" mistake) (fun () ->
                Expect.isNonEmpty (transitionOverDrawn transition (Tally()) seeds.Head) "it disagrees with the oracle")

        for mistake, store in mistakenStores do
            testCase (sprintf "a store %s fails the comparison" mistake) (fun () ->
                Expect.isNonEmpty (storeOverDrawn store (Tally()) seeds.Head) "it disagrees with the oracle")
    ]
