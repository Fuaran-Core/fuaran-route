// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// What a decision answered and what it asked, as values that compare. An admission has no equality of its own.
module Fuaran.Route.Tests.Observed

open Fuaran.Route

/// A row, by its position in the surface, with what its captures read.
type Matched = { Row: int; Captures: Captured list }

[<RequireQualifiedAccess>]
type Answered<'principal, 'scope, 'requirement> =
    | Serve of Caller<'principal, 'scope> * Matched
    | NeedsApproval of 'principal * 'scope * 'requirement * Matched
    | Refused of Refused

/// One call of a stage, with what it was asked about.
[<RequireQualifiedAccess>]
type Call<'principal, 'scope, 'requirement> =
    | Identify
    | IsCrossSite
    | Narrow of 'principal * row: int
    | Admit of 'principal * 'scope * 'requirement
    | IsWithinFloodLimit of Caller<'principal, 'scope> * row: int * FloodLimit

/// The position of a row. The rows of a valid surface are all different, so a row is found by its value.
let position (surface: ValidatedSurface<'requirement>) (row: Row<'requirement>) : int =
    List.findIndex ((=) row) surface.Surface.Rows

let matched (surface: ValidatedSurface<'requirement>) (value: MatchedRequest<'requirement>) : Matched = {
    Row = position surface value.Row
    Captures = value.Captures
}

let answered (surface: ValidatedSurface<'requirement>) (verdict: Verdict<'principal, 'scope, 'requirement>) =
    match verdict with
    | Verdict.Serve admission -> Answered.Serve(admission.Caller, matched surface admission.Matched)
    | Verdict.NeedsApproval approval ->
        Answered.NeedsApproval(
            approval.Principal,
            approval.Scope,
            approval.Requirement,
            matched surface approval.Matched
        )
    | Verdict.Refused refused -> Answered.Refused refused

/// A decision over stages that record their calls: what it answered, and the calls in order.
let observe
    (surface: ValidatedSurface<'requirement>)
    (stages: Stages<'principal, 'scope, 'requirement>)
    (decide: Stages<'principal, 'scope, 'requirement> -> Async<Verdict<'principal, 'scope, 'requirement>>)
    : Answered<'principal, 'scope, 'requirement> * Call<'principal, 'scope, 'requirement> list =
    let calls = ResizeArray()

    let recording: Stages<'principal, 'scope, 'requirement> = {
        Identify =
            fun request ->
                calls.Add Call.Identify
                stages.Identify request
        IsCrossSite =
            fun request ->
                calls.Add Call.IsCrossSite
                stages.IsCrossSite request
        Narrow =
            fun principal row ->
                calls.Add(Call.Narrow(principal, position surface row))
                stages.Narrow principal row
        Admit =
            fun principal scope requirement ->
                calls.Add(Call.Admit(principal, scope, requirement))
                stages.Admit principal scope requirement
        IsWithinFloodLimit =
            fun request caller row limit ->
                calls.Add(Call.IsWithinFloodLimit(caller, position surface row, limit))
                stages.IsWithinFloodLimit request caller row limit
    }

    let verdict = decide recording |> Async.RunSynchronously
    answered surface verdict, List.ofSeq calls
