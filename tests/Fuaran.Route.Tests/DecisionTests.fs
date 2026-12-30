// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Decision`: what the corpus of decisions cannot say. The types leave no way round the decision, and the
/// two steps answer for a request that is hostile or null.
module Fuaran.Route.Tests.DecisionTests

open System
open System.Reflection
open System.Text.Json
open Expecto
open Microsoft.FSharp.Reflection
open Fuaran.Route

let private everyMember =
    BindingFlags.Public
    ||| BindingFlags.Static
    ||| BindingFlags.Instance
    ||| BindingFlags.DeclaredOnly

let private exported =
    typeof<Method>.Assembly.GetExportedTypes()
    |> Array.collect (fun t -> Array.append [| t |] (t.GetNestedTypes()))
    |> Array.distinct

/// Every public method, a property's among them, whose answer is or holds a value of this type. A type parameter could
/// stand for it, and no public function answers one the caller did not supply.
let private answering (sought: Type) = [
    for t in exported do
        for m in t.GetMethods everyMember do
            let rec holds (answer: Type) =
                (answer.IsGenericType && answer.GetGenericTypeDefinition() = sought)
                || (answer.IsGenericType && Array.exists holds (answer.GetGenericArguments()))
                || (answer.IsArray && holds (answer.GetElementType()))

            if holds m.ReturnType then
                sprintf "%s.%s" (t.Name.Split('`').[0]) m.Name
]

let private stagesThatRaise: Stages<string, int, string> =
    let raised name = async { return failwithf "the stage %s was asked" name }

    {
        Identify = fun _ -> raised "identify"
        IsCrossSite = fun _ -> raised "crossSite"
        Narrow = fun _ _ -> raised "narrow"
        Admit = fun _ _ _ -> raised "admit"
        IsWithinFloodLimit = fun _ _ _ _ -> raised "flood"
    }

/// A surface that answers every path a rule might let through, and rules that let most requests through.
let private open' =
    let everything =
        match Pattern.read "/{*rest}" with
        | Ok pattern ->
            Kind.Page {
                Methods = Set.singleton Method.Get
                Pattern = pattern
            }
        | Error why -> failtestf "%A" why

    CorpusTests.validated {
        Rows = [
            Corpus.row everything (Requirement.Public "a test")
            Corpus.row Kind.Fallback (Requirement.Public "a test")
        ]
        ReservedPrefixes = []
    }

let private rules: HeadRules =
    let limit: HeaderLimit = { Fields = 10u; Characters = 100u }

    {
        Hosts = [ "app.example" ]
        Headers = {
            Api = limit
            Page = limit
            Asset = limit
            Inbound = limit
        }
        DevelopmentBuild = false
    }

let private get (target: string) : RequestHead = {
    Method = "GET"
    Target = target
    Headers = [
        {
            Field = "Host"
            Content = "app.example"
        }
    ]
    UnannouncedBody = false
}

let private refusedBecause (request: RequestHead) =
    match Decision.head rules open' request with
    | Error refused -> Some refused.Reason
    | Ok _ -> None

let tests =
    testList "Decision" [
        testCase "only the admission step makes an admission" (fun () ->
            let admission = typedefof<Admission<_, _, _>>
            Expect.isEmpty (admission.GetConstructors()) "no public constructor"
            Expect.isTrue admission.IsSealed "nothing can derive from it"
            Expect.isFalse (FSharpType.IsRecord admission || FSharpType.IsUnion admission) "nothing can copy one"

            Expect.equal
                (answering admission)
                [ "Serve.get_Item" ]
                "one is read out of a verdict to serve, and no function answers one by itself")

        testCase "only the head step makes a matched request" (fun () ->
            let matched = typedefof<MatchedRequest<_>>
            Expect.isEmpty (matched.GetConstructors()) "no public constructor"
            Expect.isFalse (FSharpType.IsRecord matched || FSharpType.IsUnion matched) "nothing can copy one"

            Expect.equal
                (List.sort (answering matched))
                [ "Admission.get_Matched"; "Approval.get_Matched"; "Decision.head" ]
                "the head step answers one, and what the admission step answers holds it")

        testCase "a handler takes an admission, and there is no other handler type" (fun () ->
            let delegates =
                exported |> Array.filter (fun t -> typeof<Delegate>.IsAssignableFrom t)

            Expect.equal delegates [| typedefof<RouteHandler<_, _, _, _>> |] "one delegate"

            let takes = delegates.[0].GetMethod("Invoke").GetParameters()
            Expect.hasLength takes 1 "one parameter"

            Expect.equal
                (takes.[0].ParameterType.GetGenericTypeDefinition())
                typedefof<Admission<_, _, _>>
                "it is the admission")

        testCase "no serialised text is read back as an admission" (fun () ->
            for text in [ "{}"; """{"Caller":null,"Matched":null}"""; """{"caller":{},"matched":{}}""" ] do
                Expect.throws
                    (fun () -> JsonSerializer.Deserialize<Admission<string, int, string>> text |> ignore)
                    text)

        testCase "a reason and what is told hold no text of the request" (fun () ->
            for case in FSharpType.GetUnionCases typeof<Reason> do
                Expect.isEmpty (case.GetFields()) case.Name

            let told = [
                for case in FSharpType.GetUnionCases typeof<Told> do
                    for field in case.GetFields() -> field.PropertyType
            ]

            Expect.equal told [ typeof<Set<Method>> ] "the methods a path answers, and nothing else")

        testCase "no stage is asked about a request the head step refuses" (fun () ->
            let mutable refused = 0

            for vector in Corpus.heads.Value do
                let valid = CorpusTests.validated vector.Surface

                for request, expected in vector.Requests do
                    match expected with
                    | Ok _ -> ()
                    | Error expected ->
                        refused <- refused + 1

                        let verdict, calls =
                            Observed.observe valid stagesThatRaise (fun stages ->
                                Decision.decide vector.Rules valid stages request)

                        Expect.isEmpty calls (sprintf "%A" request)
                        Expect.equal verdict (Observed.Answered.Refused expected) (sprintf "%A" request)

            Expect.isGreaterThan refused 100 "the corpus holds refusals to ask about")

        testCase "what is not good is decided as nobody on a public row, and refused on any other" (fun () ->
            let mutable publicRows = 0
            let mutable otherRows = 0

            for vector in Corpus.decisions.Value do
                let valid = CorpusTests.validated vector.Surface

                match Decision.head vector.Rules valid vector.Request with
                | Error _ -> ()
                | Ok matched ->
                    for isCrossSite in [ false; true ] do
                        for isWithin in [ false; true ] do
                            let decidedFor identity =
                                Observed.observe
                                    valid
                                    {
                                        stagesThatRaise with
                                            Identify = fun _ -> async.Return identity
                                            IsCrossSite = fun _ -> async.Return isCrossSite
                                            IsWithinFloodLimit = fun _ _ _ _ -> async.Return isWithin
                                    }
                                    (fun stages -> Decision.admit stages matched)

                            let verdict, calls = decidedFor Identity.Refused

                            match matched.Row.Requirement with
                            | Requirement.Public _ ->
                                publicRows <- publicRows + 1
                                Expect.equal (verdict, calls) (decidedFor Identity.Anonymous) vector.Name
                            | Requirement.Required _ ->
                                otherRows <- otherRows + 1
                                Expect.equal calls [ Observed.Call.Identify ] vector.Name

                                match verdict with
                                | Observed.Answered.Refused refused ->
                                    Expect.equal refused.Reason Reason.CredentialRefused vector.Name
                                | other -> failtestf "%s: %A" vector.Name other

            Expect.isGreaterThan publicRows 20 "public rows were asked about"
            Expect.isGreaterThan otherRows 20 "other rows were asked about")

        testCase "a hostile target is refused wherever it stands in a path" (fun () ->
            let hostile = [
                "a%2Fb", Reason.EncodedSlash
                "a%2fb", Reason.EncodedSlash
                "..", Reason.DotSegment
                ".", Reason.DotSegment
                "%2E%2E", Reason.DotSegment
                "%2e.", Reason.DotSegment
                "a\\b", Reason.Backslash
                "a%5cb", Reason.Backslash
                "a\000b", Reason.Nul
                "a%00b", Reason.Nul
                "a%C0%AFb", Reason.OverlongEncoding
                "%C0%AE%C0%AE", Reason.OverlongEncoding
                "%E0%80%AF", Reason.OverlongEncoding
                "%F0%80%80%AF", Reason.OverlongEncoding
                "a%", Reason.MalformedEncoding
                "%u002e", Reason.MalformedEncoding
            ]

            for piece, reason in hostile do
                for before in [ "/"; "/x/"; "//" ] do
                    for after in [ ""; "/"; "/x"; "?a=1" ] do
                        let target = before + piece + after
                        Expect.equal (refusedBecause (get target)) (Some reason) target)

        testCase "the target is matched as it was sent, and handed on as it was sent" (fun () ->
            for path in [ "/a%20b/c%C3%A9"; "/a//b/"; "/%41"; "/a+b;c=d" ] do
                match Decision.head rules open' (get (path + "?q=%2F")) with
                | Ok matched ->
                    Expect.equal matched.Request.Target (path + "?q=%2F") "the target"

                    Expect.equal
                        matched.Captures
                        [
                            {
                                Name = "rest"
                                Value = path.Substring 1
                            }
                        ]
                        "the capture"
                | Error refused -> failtestf "%s: %A" path refused)

        testCase "a repeated query key changes neither the row nor the captures" (fun () ->
            for vector in Corpus.heads.Value do
                let valid = CorpusTests.validated vector.Surface

                for request, expected in vector.Requests do
                    match expected with
                    | Ok expected when not (request.Target.Contains '?') ->
                        for query in [ "?a=1&a=2"; "?id=7&id=8"; "?rest=x&rest=y&rest=z" ] do
                            let repeated = {
                                request with
                                    Target = request.Target + query
                            }

                            Expect.equal
                                (Decision.head vector.Rules valid repeated |> Result.map (Observed.matched valid))
                                (Ok expected)
                                repeated.Target
                    | _ -> ())

        testCase "a request made of nulls is refused, not raised" (fun () ->
            Expect.equal (refusedBecause Unchecked.defaultof<RequestHead>) (Some Reason.NotOriginForm) "no request"
            Expect.equal (refusedBecause (get null)) (Some Reason.NotOriginForm) "no target"

            Expect.equal (refusedBecause { get "/" with Method = null }) (Some Reason.MethodNotAnswered) "no method"

            Expect.equal
                (refusedBecause {
                    get "/" with
                        Headers = Unchecked.defaultof<HeaderField list>
                })
                (Some Reason.HostNotDeclared)
                "no headers"

            Expect.equal
                (refusedBecause {
                    get "/" with
                        Headers = [ Unchecked.defaultof<HeaderField>; { Field = "Host"; Content = null } ]
                })
                (Some Reason.HostNotDeclared)
                "a header with no name, and a host with no text"

            Expect.equal
                (Decision.head { rules with Hosts = [ null ] } open' (get "/")
                 |> Result.map ignore
                 |> Result.mapError _.Reason)
                (Error Reason.HostNotDeclared)
                "a declared host with no text")

        testCase "a stage that raises serves nothing" (fun () ->
            Expect.throwsC
                (fun () ->
                    Decision.decide rules open' stagesThatRaise (get "/a")
                    |> Async.RunSynchronously
                    |> ignore)
                (fun raised -> Expect.stringContains raised.Message "identify" "what the stage raised"))
    ]
