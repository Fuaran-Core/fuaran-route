// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto runner. `--filter <text>` runs the tests whose name holds the text, and a filter that selects no test is
/// refused.
module Fuaran.Route.AspNetCore.Tests.Program

open Expecto
open Fuaran.Route.Tests

let private families = [ RequestTests.tests; ResponseTests.tests; StreamTests.tests; StartTests.tests ]

/// One after another. A test here blocks a thread while it reads its socket, and the server it asks needs one to answer.
let private tests =
    testSequenced
    <| testList "Fuaran.Route.AspNetCore" [
        yield! families

        testCase "the names the claims ladder reads from the source are those of the cases that run" (fun () ->
            let running = [
                for family in families do
                    for test in Test.toTestCodeList family -> test.name
            ]

            let read = [
                for family, _ in CaseNames.adapterFamilies do
                    for name in (CaseNames.ofAdapterFamily Corpus.repoRoot family).Value -> [ family; name ]
            ]

            Expect.equal read running "each family, name for name")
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
