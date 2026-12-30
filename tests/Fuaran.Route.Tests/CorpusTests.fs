// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The library over every vector of the corpus.
module Fuaran.Route.Tests.CorpusTests

open Expecto
open Fuaran.Route

let private validated (surface: Surface<'requirement>) =
    match Surface.validate RawRows.Allowed surface with
    | Ok valid -> valid
    | Error refusals -> failtestf "the surface is refused: %A" refusals

/// The position of the row that answers. The rows of a valid surface are all different.
let answer (valid: ValidatedSurface<'requirement>) (request: Request) : int option =
    Surface.find valid request
    |> Option.map (fun row -> List.findIndex ((=) row) valid.Surface.Rows)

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
    ]
