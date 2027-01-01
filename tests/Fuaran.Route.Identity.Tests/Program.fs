// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto runner.
module Fuaran.Route.Identity.Tests.Program

open Expecto
open Fuaran.Route.Tests

let private families = [
    IdentifyTests.tests
    CookieTests.tests
    StreamTests.tests
    SignInTests.tests
    StartTests.tests
]

/// One after another. A test here blocks a thread while it waits, and the server it asks needs one to answer.
let private tests =
    testSequenced
    <| testList "Fuaran.Route.Identity" [
        yield! families

        testCase "the names the claims ladder reads from the source are those of the cases that run" (fun () ->
            let running = [
                for family in families do
                    for test in Test.toTestCodeList family -> test.name
            ]

            let read = [
                for family, _ in CaseNames.sessionFamilies do
                    for name in (CaseNames.ofSessionFamily Corpus.repoRoot family).Value -> [ family; name ]
            ]

            Expect.equal read running "each family, name for name")
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
