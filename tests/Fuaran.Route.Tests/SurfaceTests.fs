// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// What the corpus cannot say: what the types rule out, and what holds over drawn surfaces.
module Fuaran.Route.Tests.SurfaceTests

open System
open System.Reflection
open Expecto
open Fuaran.Route

let private page (path: string) : Kind =
    match Pattern.read path with
    | Ok pattern ->
        Kind.Page {
            Methods = Set.singleton Method.Get
            Pattern = pattern
        }
    | Error why -> failtestf "%s: %A" path why

let private shuffled (rng: Random) (surface: Surface<int>) =
    let rows = Array.ofList surface.Rows
    rng.Shuffle rows

    {
        surface with
            Rows = List.ofArray rows
    }

let tests =
    testList "Surface" [
        testCase "only validation makes a validated surface" (fun () ->
            // Reflection stands in for a compiler here: a caller outside the assembly sees no constructor, and no
            // member that returns one but `Surface.validate`.
            Expect.isEmpty (typeof<ValidatedSurface<int>>.GetConstructors()) "no public constructor"

            let makers = [
                for t in typeof<Method>.Assembly.GetExportedTypes() do
                    for m in t.GetMethods(BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.Instance) do
                        if (string m.ReturnType).Contains "ValidatedSurface" then
                            m.Name
            ]

            Expect.equal makers [ "validate" ] "the one function that answers one")

        testCase "a row is built with every field, its requirement among them" (fun () ->
            // An F# record has one constructor, which takes every field; the row's type offers no other way in, and
            // none of its fields is an option whose absence could be read as a default.
            let constructors = typeof<Row<int>>.GetConstructors()
            Expect.hasLength constructors 1 "one constructor"

            Expect.equal
                [ for p in constructors.[0].GetParameters() -> p.ParameterType ]
                [ typeof<Kind>; typeof<Requirement<int>>; typeof<Limits>; typeof<Exposure> ]
                "it takes the kind, the requirement, the limits and the exposure")

        testCase "raw rows are counted" (fun () ->
            let raw path =
                match page path with
                | Kind.Page matching -> Corpus.row (Kind.Raw matching) (Requirement.Required 0)
                | _ -> failtest "not a page"

            let surface = {
                Rows = [ raw "/a"; Corpus.row (page "/b") (Requirement.Required 0); raw "/c" ]
                ReservedPrefixes = []
            }

            match Surface.validate RawRows.Allowed surface with
            | Ok valid -> Expect.equal valid.RawRowCount 2 "two raw rows"
            | Error refusals -> failtestf "refused: %A" refusals)

        testCase "a request with no path or no method is answered by no row" (fun () ->
            let surface = {
                Rows = [ Corpus.row Kind.Fallback (Requirement.Required 0) ]
                ReservedPrefixes = []
            }

            match Surface.validate RawRows.Refused surface with
            | Ok valid ->
                Expect.isNone (Surface.find valid { Method = "GET"; Path = null }) "no path"
                Expect.isNone (Surface.find valid { Method = null; Path = "/" }) "no method"
            | Error refusals -> failtestf "refused: %A" refusals)

        testCase "the order of the rows changes no answer" (fun () ->
            let rng = Random 20261229
            let mutable compared = 0

            for _ in 1..4000 do
                let surface = Draw.surface rng

                match
                    Surface.validate RawRows.Allowed surface, Surface.validate RawRows.Allowed (shuffled rng surface)
                with
                | Ok valid, Ok other ->
                    for request in Draw.requests rng surface do
                        compared <- compared + 1

                        Expect.equal
                            (Surface.find other request)
                            (Surface.find valid request)
                            (sprintf "%A over %A" request surface)
                | Error _, Error _ -> ()
                | one, other -> failtestf "valid in one order only: %A and %A" one other

            Expect.isGreaterThan compared 5000 "requests compared")

        testCase "a drawn pattern with no defect is read back from what is written" (fun () ->
            let rng = Random 7

            for _ in 1..5000 do
                let pattern = Draw.pattern rng

                match Pattern.defects pattern with
                | [] -> Expect.equal (Pattern.read (Pattern.write pattern)) (Ok pattern) (Pattern.write pattern)
                | _ -> Expect.notEqual (Pattern.read (Pattern.write pattern)) (Ok pattern) (Pattern.write pattern))
    ]
