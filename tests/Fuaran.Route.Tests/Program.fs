// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto runner. `--filter <text>` runs the tests whose name holds the text, which is how the proof leg asks
/// for its families, and a filter that selects no test is refused.
module Fuaran.Route.Tests.Program

open Expecto

let private tests =
    testList "Fuaran.Route" [
        CorpusTests.tests
        SurfaceTests.tests
        DecisionTests.tests
        Differential.tests
        DecisionDifferential.tests
        ServeTests.tests
        ServeDifferential.tests
        ReplayTests.tests
        ReplayDifferential.tests
        Ladder.tests
    ]

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | "--filter" :: hint :: rest ->
        let selected =
            Test.filter "." (fun parts -> (String.concat "." parts).Contains hint) tests

        let count = Test.toTestCodeList selected |> Seq.length

        if count = 0 then
            eprintfn "the filter %A selects no test; a run of nothing cannot pass" hint
            2
        else
            printfn "filter %A selects %d test(s)" hint count
            runTestsWithCLIArgs [] (Array.ofList rest) selected
    | _ -> runTestsWithCLIArgs [] argv tests
