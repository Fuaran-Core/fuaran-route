// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Acts on replay records as values, and the two things that answer them: the library's transition over a record, and
/// a store. An act names an attempt by a number, because a store makes its own identities.
module Fuaran.Route.Tests.ReplayActs

open System
open System.Collections.Generic
open Fuaran.Route

[<RequireQualifiedAccess>]
type Act =
    | Begin of attempt: int * ReplayCall
    | Complete of attempt: int * reply: string * keepFor: TimeSpan
    | Abandon of attempt: int

[<RequireQualifiedAccess>]
type Answer =
    | Begun of ReplayOutcome<string>
    | Hold of ReplayHold

/// An act, with what it is done to and when.
type Placed = {
    Id: ReplayId
    Now: DateTimeOffset
    Act: Act
}

/// The identity a number stands for.
let attempt (number: int) : ReplayAttempt =
    ReplayAttempt(Guid(number, 0s, 0s, Array.zeroCreate 8))

let idOf (scope: string) (key: string) : ReplayId = {
    Scope = (ReplayScope.ofCaller scope).Value
    Key = (ReplayKey.read key).Value
}

/// The library's transition. It is a value, so that a copy with a mistake in it can stand in its place.
type Transition = {
    OnBegin:
        ReplayCall
            -> ReplayAttempt
            -> DateTimeOffset
            -> ReplayRecord<string> option
            -> ReplayRecord<string> option * ReplayOutcome<string>
    OnComplete:
        ReplayAttempt
            -> string
            -> TimeSpan
            -> DateTimeOffset
            -> ReplayRecord<string> option
            -> ReplayRecord<string> option * ReplayHold
    OnAbandon:
        ReplayAttempt -> DateTimeOffset -> ReplayRecord<string> option -> ReplayRecord<string> option * ReplayHold
}

let shipped: Transition = {
    OnBegin = Replay.onBegin
    OnComplete = Replay.onComplete
    OnAbandon = Replay.onAbandon
}

let apply (transition: Transition) (act: Act) (now: DateTimeOffset) (found: ReplayRecord<string> option) =
    match act with
    | Act.Begin(number, call) ->
        let left, outcome = transition.OnBegin call (attempt number) now found
        left, Answer.Begun outcome
    | Act.Complete(number, reply, keepFor) ->
        let left, hold = transition.OnComplete (attempt number) reply keepFor now found
        left, Answer.Hold hold
    | Act.Abandon number ->
        let left, hold = transition.OnAbandon (attempt number) now found
        left, Answer.Hold hold

/// What the transition answers to acts under many ids, from nothing kept.
let overRecords (transition: Transition) (acts: Placed list) : Answer list =
    let records = Dictionary<ReplayId, ReplayRecord<string>>()

    [
        for placed in acts do
            let found =
                match records.TryGetValue placed.Id with
                | true, record -> Some record
                | _ -> None

            let left, answer = apply transition placed.Act placed.Now found

            match left with
            | Some record -> records.[placed.Id] <- record
            | None -> records.Remove placed.Id |> ignore

            answer
    ]

/// What a store answers to the same acts. The attempt it gives a begin is remembered under the act's number, and an
/// act by a number that was never told to run is by an attempt the store never gave.
let overStore (store: ReplayStore<string>) (acts: Placed list) : Answer list =
    let given = Dictionary<int, ReplayAttempt>()

    let attemptOf (number: int) =
        match given.TryGetValue number with
        | true, attempt -> attempt
        | _ -> attempt number

    [
        for placed in acts do
            match placed.Act with
            | Act.Begin(number, call) ->
                match store.Begin placed.Id call placed.Now |> Async.RunSynchronously with
                | ReplayOutcome.Run made ->
                    given.[number] <- made
                    Answer.Begun(ReplayOutcome.Run(attempt number))
                | outcome -> Answer.Begun outcome
            | Act.Complete(number, reply, keepFor) ->
                store.Complete placed.Id (attemptOf number) reply keepFor placed.Now
                |> Async.RunSynchronously
                |> Answer.Hold
            | Act.Abandon number ->
                store.Abandon placed.Id (attemptOf number) placed.Now
                |> Async.RunSynchronously
                |> Answer.Hold
    ]
