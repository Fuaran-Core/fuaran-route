// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The names of the test cases of another test project, read from its source. The claims ladder names cases of the
/// adapter's tests, and this project, which the proof leg runs, does not take their web server on. The adapter's project
/// holds what is read here to the tests it runs, name for name, so a case that is only written of is found there.
module Fuaran.Route.Tests.CaseNames

open System.IO
open System.Text.RegularExpressions

let private adapterProject = "tests/Fuaran.Route.AspNetCore.Tests"

/// Each family of the adapter's tests, with the file that holds the whole of it.
let adapterFamilies: (string * string) list = [
    "Adapter.Request", adapterProject + "/RequestTests.fs"
    "Adapter.Response", adapterProject + "/ResponseTests.fs"
    "Adapter.Streams", adapterProject + "/StreamTests.fs"
    "Adapter.Start", adapterProject + "/StartTests.fs"
]

/// The names a file gives its cases, where each is written out after `testCase`.
let private written (path: string) : string list = [
    for m in Regex.Matches(File.ReadAllText path, "\\btestCase\\s+\"([^\"\\\\]*)\"") -> m.Groups.[1].Value
]

/// The names of the cases of a family of the adapter's tests, or none where it has no such family.
let ofAdapterFamily (root: string) (family: string) : string list option =
    adapterFamilies
    |> List.tryFind (fst >> (=) family)
    |> Option.map (fun (_, file) -> written (Path.Combine(root, file)))
