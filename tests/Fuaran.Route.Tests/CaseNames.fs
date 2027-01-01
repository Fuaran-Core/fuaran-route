// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The names of the test cases of other test projects, read from their source. The claims ladder names cases of the
/// adapter's tests, of the loopback's and of the sessions', and this project, which the proof leg runs, does not take their web server on.
/// Each of those projects holds what is read here to the tests it runs, name for name, so a case that is only written of is
/// found there.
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

let private loopbackProject = "tests/Fuaran.Route.Testing.Tests"

/// Each family of the loopback's tests, with the file that holds the whole of it.
let loopbackFamilies: (string * string) list = [
    "Loopback.Request", loopbackProject + "/RequestTests.fs"
    "Loopback.Response", loopbackProject + "/ResponseTests.fs"
    "Loopback.Streams", loopbackProject + "/StreamTests.fs"
    "Loopback.Helpers", loopbackProject + "/HelperTests.fs"
    "Loopback.Kestrel", loopbackProject + "/KestrelTests.fs"
]

let private sessionProject = "tests/Fuaran.Route.Identity.Tests"

/// Each family of the sessions' tests, with the file that holds the whole of it.
let sessionFamilies: (string * string) list = [
    "Sessions.Identify", sessionProject + "/IdentifyTests.fs"
    "Sessions.Cookie", sessionProject + "/CookieTests.fs"
    "Sessions.Streams", sessionProject + "/StreamTests.fs"
    "Sessions.SignIn", sessionProject + "/SignInTests.fs"
    "Sessions.Start", sessionProject + "/StartTests.fs"
]

/// The names a file gives its cases, where each is written out after `testCase`.
let private written (path: string) : string list = [
    for m in Regex.Matches(File.ReadAllText path, "\\btestCase\\s+\"([^\"\\\\]*)\"") -> m.Groups.[1].Value
]

let private ofFamily (families: (string * string) list) (root: string) (family: string) : string list option =
    families
    |> List.tryFind (fst >> (=) family)
    |> Option.map (fun (_, file) -> written (Path.Combine(root, file)))

/// The names of the cases of a family of the adapter's tests, or none where it has no such family.
let ofAdapterFamily: string -> string -> string list option =
    ofFamily adapterFamilies

/// The names of the cases of a family of the loopback's tests, or none where it has no such family.
let ofLoopbackFamily: string -> string -> string list option =
    ofFamily loopbackFamilies

/// The names of the cases of a family of the sessions' tests, or none where it has no such family.
let ofSessionFamily: string -> string -> string list option =
    ofFamily sessionFamilies
