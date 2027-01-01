// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Proofs.Ladder`: `proofs.json` agrees with this tree. Every `proved` row names a theorem and supporting
/// declarations of a model on the proof leg's roster (`proofs/modules.json`), every checked model that states a lemma
/// has a `proved` row and every lemma of it is named by one, every `tested` row names cases its family holds, every
/// `assumed` row states its assumption, class and closure, every `policy` row names a document, and every row has a
/// statement and a boundary. Beside the check, a mutation for each rule shows it refused.
module Fuaran.Route.Tests.Ladder

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Expecto

let private levels = set [ "proved"; "tested"; "assumed"; "policy" ]

let private classes =
    set [
        "domain-obligation"
        "model-bridge"
        "premise"
        "host-premise"
        "witness-obligation"
    ]

let private textOf (e: JsonElement) : string =
    if e.ValueKind = JsonValueKind.String then
        e.GetString() |> Option.ofObj |> Option.defaultValue ""
    else
        ""

let private str (e: JsonElement) (name: string) : string option =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(textOf v)
    | _ -> None

let private strings (e: JsonElement) (name: string) : string list =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> textOf x ]
    | _ -> []

let private agrees = "proofs.json agrees with this tree"

let private refusedName (what: string) = sprintf "%s is refused" what

/// One mutation of the ladder for each rule of the check.
let private mutations: (string * (string -> string)) list = [
    "a theorem that is not declared", _.Replace("\"theorem\": \"one_row_or_none\"", "\"theorem\": \"no_such_theorem\"")
    "a lemma no row names", _.Replace("\"overlapping_symmetric\"", "\"collide\"")
    "a level outside the closed set", _.Replace("\"level\": \"policy\"", "\"level\": \"guessed\"")
    "a case the family does not hold",
    _.Replace("a library that folds every path fails the comparison", "a case nobody wrote")
    "a case the adapter's family does not hold",
    _.Replace("a push waits for a client that does not read", "a case nobody wrote")
    "a case the loopback's family does not hold",
    _.Replace("a push is held while one piece waits for a reader that has stopped", "a case nobody wrote")
    "a case the sessions' family does not hold",
    _.Replace(
        "an application whose sessions are registered twice, or not at all, does not start",
        "a case nobody wrote"
    )
    "a family this tree does not hold", _.Replace("\"family\": \"Proofs.Oracle\"", "\"family\": \"Proofs.Missing\"")
    "a model off the roster", _.Replace("\"model\": \"proofs/RouteTheorems.fst\"", "\"model\": \"proofs/check.ps1\"")
    "an assumption with no class", _.Replace("\"class\": \"premise\"", "\"class\": \"hope\"")
    "a document that does not exist", _.Replace("\"document\": \"DECISIONS.md\"", "\"document\": \"DECIDED.md\"")
    "an empty boundary", (fun text -> Regex.Replace(text, "\"boundary\": \"[^\"]+\"", "\"boundary\": \"\""))
]

let private caseNames = agrees :: List.map (fst >> refusedName) mutations

/// The names of the cases a family holds.
let private casesOf (family: string) : string list option =
    let namesOf (tests: Test) =
        tests
        |> Test.toTestCodeList
        |> List.ofSeq
        |> List.map (fun test -> List.last test.name)
        |> Some

    match family with
    | "Decision" -> namesOf DecisionTests.tests
    | "Proofs.Oracle" -> namesOf Differential.tests
    | "Proofs.Decision" -> namesOf DecisionDifferential.tests
    | "Serve" -> namesOf ServeTests.tests
    | "Proofs.Serve" -> namesOf ServeDifferential.tests
    | "Proofs.Replay" -> namesOf ReplayDifferential.tests
    | "Replay" -> namesOf ReplayTests.tests
    | "Proofs.Ladder" -> Some caseNames
    | _ ->
        CaseNames.ofAdapterFamily Corpus.repoRoot family
        |> Option.orElseWith (fun () -> CaseNames.ofLoopbackFamily Corpus.repoRoot family)
        |> Option.orElseWith (fun () -> CaseNames.ofSessionFamily Corpus.repoRoot family)

let private lemmasOf (modelText: string) : string list = [
    for m in Regex.Matches(modelText, @"(?ms)^let (?:rec )?(\w+)\b[^=]*?:\s*Lemma\b") -> m.Groups.[1].Value
]

/// Check `ladderText` against the repository tree at `root`, returning any failure messages.
let check (root: string) (ladderText: string) : string list =
    let failures = ResizeArray<string>()
    let fail (s: string) = failures.Add s

    let exists (relative: string) =
        File.Exists(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)))

    let roster =
        use doc =
            JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "proofs", "modules.json")))

        [
            for m in doc.RootElement.GetProperty("modules").EnumerateArray() ->
                textOf (m.GetProperty "module"), textOf (m.GetProperty "kind")
        ]

    use doc = JsonDocument.Parse ladderText
    let ladder = doc.RootElement

    if str ladder "kind" <> Some "proofs" then
        fail "the ladder's kind is not \"proofs\""

    if (str ladder "subject" |> Option.defaultValue "") = "" then
        fail "the ladder names no subject"

    let claims =
        match ladder.TryGetProperty "claims" with
        | true, c when c.ValueKind = JsonValueKind.Array -> [ for x in c.EnumerateArray() -> x ]
        | _ ->
            fail "the ladder has no claims array"
            []

    for duplicate in
        claims
        |> List.choose (fun c -> str c "id")
        |> List.countBy id
        |> List.filter (fun (_, n) -> n > 1)
        |> List.map fst do
        fail (sprintf "row id %s is not unique" duplicate)

    let named = ResizeArray<string * string>()

    for c in claims do
        let id = str c "id" |> Option.defaultValue "<no id>"
        let level = str c "level" |> Option.defaultValue ""

        if not (levels.Contains level) then
            fail (sprintf "%s: level %A is not one of proved | tested | assumed | policy" id level)

        for fieldName in [ "statement"; "boundary" ] do
            if (str c fieldName |> Option.defaultValue "").Trim() = "" then
                fail (sprintf "%s: %s is empty" id fieldName)

        match c.TryGetProperty "evidence" with
        | false, _ -> fail (sprintf "%s: no evidence" id)
        | true, ev ->
            match level with
            | "proved" ->
                let model = str ev "model" |> Option.defaultValue ""

                if not (model.StartsWith "proofs/" && model.EndsWith ".fst" && exists model) then
                    fail (sprintf "%s: model %A is not a model under proofs/" id model)
                else
                    let moduleName = model.Substring(7, model.Length - 11)

                    if not (roster |> List.exists (fun (m, _) -> m = moduleName)) then
                        fail (sprintf "%s: model %s is not on the roster (proofs/modules.json)" id moduleName)

                    let text =
                        File.ReadAllText(Path.Combine(root, model.Replace('/', Path.DirectorySeparatorChar)))

                    for name in (str ev "theorem" |> Option.toList) @ strings ev "supporting" do
                        named.Add(moduleName, name)

                        if not (Regex.IsMatch(text, sprintf "(?m)^(let rec |let |val )%s\\b" (Regex.Escape name))) then
                            fail (sprintf "%s: %s is not a top-level declaration of %s" id name model)

                    if str ev "theorem" = None then
                        fail (sprintf "%s: a proved row names no theorem" id)

                match str ev "prover" with
                | Some prover when not (exists prover) -> fail (sprintf "%s: prover %A does not exist" id prover)
                | _ -> ()
            | "tested" ->
                let family = str ev "family" |> Option.defaultValue ""

                match casesOf family with
                | None -> fail (sprintf "%s: family %A is not one this tree holds" id family)
                | Some known ->
                    let rowCases = strings ev "cases"

                    if rowCases.IsEmpty then
                        fail (sprintf "%s: a tested row names no cases" id)

                    for rowCase in rowCases do
                        if not (List.contains rowCase known) then
                            fail (sprintf "%s: case %A is not in family %s" id rowCase family)

                for fieldName in [ "host"; "model"; "artifact" ] do
                    match str ev fieldName with
                    | Some path when not (exists path) -> fail (sprintf "%s: %s %A does not exist" id fieldName path)
                    | _ -> ()
            | "assumed" ->
                if (str ev "assumption" |> Option.defaultValue "").Trim() = "" then
                    fail (sprintf "%s: an assumed row states no assumption" id)

                if not (classes.Contains(str c "class" |> Option.defaultValue "")) then
                    fail (sprintf "%s: an assumed row's class is not one of the closed set" id)

                if (str c "closes" |> Option.defaultValue "").Trim() = "" then
                    fail (sprintf "%s: an assumed row does not say what closes it" id)
            | "policy" ->
                match str ev "document" with
                | Some d when exists d -> ()
                | d -> fail (sprintf "%s: document %A does not exist" id d)
            | _ -> ()

    for m, kind in roster do
        if kind = "extracted" || kind = "proofOnly" then
            let mine =
                named |> Seq.filter (fun (model, _) -> model = m) |> Seq.map snd |> Set.ofSeq

            for lemma in lemmasOf (File.ReadAllText(Path.Combine(root, "proofs", m + ".fst"))) do
                if not (mine.Contains lemma) then
                    fail (sprintf "lemma %s of model %s is named by no proved row" lemma m)

    List.ofSeq failures

let private ladderText =
    lazy File.ReadAllText(Path.Combine(Corpus.repoRoot, "proofs.json"))


let tests =
    testList "Proofs.Ladder" [
        testCase agrees (fun () -> Expect.isEmpty (check Corpus.repoRoot ladderText.Value) "nothing disagrees")

        for what, mutate in mutations do
            testCase (refusedName what) (fun () ->
                let mutated = mutate ladderText.Value
                Expect.notEqual mutated ladderText.Value "the mutation took"
                Expect.isNonEmpty (check Corpus.repoRoot mutated) "the check refuses it")
    ]
