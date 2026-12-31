// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The library over every vector of the corpus.
module Fuaran.Route.Tests.CorpusTests

open Expecto
open Fuaran.Route

let validated (surface: Surface<'requirement>) =
    match Surface.validate RawRows.Allowed surface with
    | Ok valid -> valid
    | Error refusals -> failtestf "the surface is refused: %A" refusals

/// The position of the row that answers.
let answer (valid: ValidatedSurface<'requirement>) (request: Request) : int option =
    Surface.find valid request |> Option.map (Observed.position valid)

/// The name the corpus gives a stage.
let private nameOf (call: Observed.Call<'principal, 'scope, 'requirement>) =
    match call with
    | Observed.Call.Identify -> "identify"
    | Observed.Call.IsCrossSite -> "crossSite"
    | Observed.Call.Narrow _ -> "narrow"
    | Observed.Call.Admit _ -> "admit"
    | Observed.Call.IsWithinFloodLimit _ -> "flood"

let tests =
    testList "Corpus" [
        testList "patterns" [
            for vector in Corpus.patterns.Value ->
                testCase (sprintf "%A" vector.Text) (fun () ->
                    Expect.equal (Pattern.read vector.Text) vector.Expected "what the reader answers"

                    match vector.Expected with
                    | Ok pattern -> Expect.equal (Pattern.write pattern) vector.Text "what the writer writes"
                    | Error _ -> ())
        ]
        testList "requests" [
            for vector in Corpus.requests.Value ->
                testCase vector.Name (fun () ->
                    let valid = validated vector.Surface

                    for request, expected in vector.Requests do
                        Expect.equal (answer valid request) expected (sprintf "%s %s" request.Method request.Path))
        ]
        testList "refusals" [
            for vector in Corpus.refusals.Value ->
                testCase vector.Name (fun () ->
                    match Surface.validate vector.RawRows vector.Surface with
                    | Ok _ -> Expect.isEmpty vector.Refusals "the surface is valid"
                    | Error refusals -> Expect.equal refusals vector.Refusals "the full list, in order")
        ]
        testList "heads" [
            for vector in Corpus.heads.Value ->
                testCase vector.Name (fun () ->
                    let valid = validated vector.Surface

                    for request, expected in vector.Requests do
                        Expect.equal
                            (Decision.head vector.Rules valid request |> Result.map (Observed.matched valid))
                            expected
                            (sprintf "%A" request))
        ]
        testList "decisions" [
            for vector in Corpus.decisions.Value ->
                testCase vector.Name (fun () ->
                    let valid = validated vector.Surface

                    let verdict, calls =
                        Observed.observe valid vector.Stages (fun stages ->
                            Decision.decide vector.Rules valid stages vector.Request)

                    Expect.equal verdict vector.Verdict "the verdict"
                    Expect.equal (List.map nameOf calls) vector.Calls "the stages asked, in order")
        ]
        testList "servings" [
            for vector in Corpus.servings.Value ->
                testCase vector.Name (fun () ->
                    Expect.equal
                        (Served.serve Serve.request (vector.Case(validated vector.Surface)))
                        vector.Expected
                        "what ran, what was answered and what was noted")
        ]
        testList "bindings" [
            for vector in Corpus.bindings.Value ->
                testCase vector.Name (fun () ->
                    let handler _ _ = Served.never

                    let bound =
                        vector.Bindings
                        |> List.map (fun (row, form, hasVerifier) ->
                            if hasVerifier then
                                RowBinding.inbound form row (fun _ _ -> Served.never) handler
                            else
                                RowBinding.create form row handler)
                        |> ServedSurface.bind (validated vector.Surface)

                    match bound with
                    | Error faults -> Expect.equal faults vector.Faults "the full list, in order"
                    | Ok served ->
                        Expect.isEmpty vector.Faults "the bindings fit"

                        Expect.equal
                            [
                                for binding in served.Bindings -> binding.Row, binding.Form, binding.HasVerifier
                            ]
                            [
                                for row in vector.Surface.Rows ->
                                    vector.Bindings |> List.find (fun (kind, _, _) -> kind = row.Kind)
                            ]
                            "the binding of each row, in the order of the rows")
        ]
        testList "replays" [
            for vector in Corpus.replays.Value ->
                testCase vector.Name (fun () ->
                    let acts, expected = List.unzip vector.Acts
                    Expect.equal (ReplayActs.overRecords ReplayActs.shipped acts) expected "the transition"
                    Expect.equal (ReplayActs.overStore (ReplayMemory().Store) acts) expected "the memory store")
        ]
        testList "replay digests" [
            for vector in Corpus.replayDigests.Value ->
                testCase (sprintf "%A with %d byte(s)" vector.Called vector.Arguments.Length) (fun () ->
                    let digest = ReplayDigest.compute vector.Called vector.Arguments
                    Expect.equal digest.Text vector.Digest "the digest"
                    Expect.equal (ReplayDigest.read vector.Digest) (Some digest) "read back from its text")
        ]
        testList "replay keys" [
            for text, isKey in Corpus.replayKeys.Value ->
                testCase (sprintf "%A" text) (fun () ->
                    let expected = if isKey then Some text else None
                    Expect.equal (ReplayKey.read text |> Option.map _.Text) expected "whether it is a key")
        ]
    ]
