// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto runner.
module Fuaran.Route.Testing.Tests.Program

open Expecto
open Fuaran.Route.Tests

let private families = [
    RequestTests.tests
    ResponseTests.tests
    StreamTests.tests
    HelperTests.tests
    KestrelTests.tests
]

/// One after another. A test here blocks a thread while it waits, and what it asks needs one to answer.
let private tests =
    testSequenced
    <| testList "Fuaran.Route.Testing" [
        yield! families

        testCase "the names the claims ladder reads from the source are those of the cases that run" (fun () ->
            let running = [
                for family in families do
                    for test in Test.toTestCodeList family -> test.name
            ]

            let read = [
                for family, _ in CaseNames.loopbackFamilies do
                    for name in (CaseNames.ofLoopbackFamily Corpus.repoRoot family).Value -> [ family; name ]
            ]

            Expect.equal read running "each family, name for name")
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
