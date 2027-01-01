// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Loopback.Request`: what the table is given of what a client sent, and that what is then decided,
/// answered and noted is what `Serve.request` says.
module Fuaran.Route.Testing.Tests.RequestTests

open System
open Expecto
open Fuaran.Route
open Fuaran.Route.Testing
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Testing.Tests.InProcess
open Fuaran.Transport

let private validated (name: string) (surface: Surface<string>) =
    Surface.validate RawRows.Allowed surface
    |> Result.defaultWith (failtestf "%s: %A" name)

/// Stages that let everything through, so that what the head step answers is what differs.
let private open': Stages<string, string, string> = {
    (hostOf (Handed())).Stages with
        Identify = fun _ -> async.Return(Identity.Identified "ann")
}

/// The request as the table was given it, and nothing served.
let givenWith (options: LoopbackOptions) (request: HttpByteRequest) : ServerRequest =
    let mutable given = None

    let options = {
        options with
            AsSent =
                fun sent ->
                    let sent = options.AsSent sent
                    given <- Some sent
                    sent
    }

    (Loopback.transport options (hostFor (Handed())) (tableOf [])).SendBytes request
    |> Served.within
    |> ignore

    given.Value

let given = givenWith (Loopback.toHost "app.example")

let private linesOf (request: ServerRequest) = [ for header in request.Head.Headers -> header.Field, header.Content ]

let private bodyOf (request: ServerRequest) : byte[] list =
    let rec next read =
        match Served.within (request.ReadPiece()) with
        | Some piece -> next (piece.ToArray() :: read)
        | None -> List.rev read

    next []

/// Targets that two readers could take for two paths.
let private hostile = [
    "/a/../b"
    "/a%2Fb"
    "/a%00b"
    "/a\\b"
    "//b"
    "/./b"
    "/%61"
    "/a//b/"
    "/b?x=/../%2F"
]

let private textRow = [ route "/b" (fun _ _ -> async.Return(Served.answerOf 200 "b")) ]

let tests =
    testList "Loopback.Request" [
        testCase "every serving of the corpus is answered through the loopback as the corpus says" (fun () ->
            for vector in Corpus.servings.Value do
                let case = vector.Case(validated vector.Name vector.Surface)
                Expect.equal (Served.serve (exactly _.Target) case) vector.Expected vector.Name

            Expect.equal Corpus.servings.Value.Length 30 "and there are this many")

        testCase "every head of the corpus is decided, answered and noted as the serve function does" (fun () ->
            let mutable byAddress = 0

            for vector in Corpus.heads.Value do
                let surface = validated vector.Name vector.Surface

                for head, _ in vector.Requests do
                    let case: Served.Case<string, string, string> = {
                        Surface = surface
                        Rules = vector.Rules
                        Stages = open'
                        Request = head
                        Pieces = []
                        Verified = Some true
                        Handling = Served.Handling.Reads
                    }

                    let expected = Served.serve Serve.request case
                    let what = $"%s{vector.Name}: %A{head}"
                    Expect.equal (Served.serve (exactly _.Target) case) expected what

                    // Where a head has no `Host` line, its address would name one.
                    let hasHost = List.exists (sameName "Host") head.Headers

                    if hasHost && not (isNull head.Target) && head.Target.StartsWith '/' then
                        byAddress <- byAddress + 1

                        Expect.equal
                            (Served.serve (exactly (fun head -> "http://app.example" + head.Target)) case)
                            expected
                            $"by its address, {what}"

            Expect.isGreaterThan byAddress 40 "most are sent by an address too")

        testCase "a target is given as it was written, from a path and from an address" (fun () ->
            for target in hostile do
                for url in [ target; "http://app.example" + target; "HTTPS://app.example" + target ] do
                    Expect.equal (given (getBytes url)).Head.Target target url

                    let answer =
                        (transportOver (Handed()) textRow).SendBytes(getBytes url) |> Served.within

                    let direct =
                        Serve.request (hostFor (Handed())) (tableOf textRow) {
                            Head = {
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
                            ReadPiece = fun () -> async.Return None
                        }
                        |> Served.within

                    Expect.equal answer.StatusCode direct.Status $"{url} is answered as the target is"

                    Expect.equal
                        (answer.StatusCode = 200)
                        (target.StartsWith("/b", StringComparison.Ordinal))
                        $"{url} is not answered by the row another reading leads to")

        testCase "what an address names and what it leaves out" (fun () ->
            for url, target, host in
                [
                    "/a", "/a", "app.example"
                    "http://other.example/a", "/a", "other.example"
                    "http://other.example", "/", "other.example"
                    "http://other.example?q=1", "/?q=1", "other.example"
                    "http://app.example@other.example/a@b", "/a@b", "other.example"
                    "http://user:word@other.example/a", "/a", "other.example"
                    "http://other.example:80/a", "/a", "other.example"
                    "https://other.example:443/a", "/a", "other.example"
                    "http://other.example:443/a", "/a", "other.example:443"
                    "http://other.example\\b/a", "/a", "other.example\\b"
                    "http:///a", "/a", ""
                    "//other.example/a", "//other.example/a", "app.example"
                    "a", "a", "app.example"
                    "", "", "app.example"
                    "ftp://other.example/a", "ftp://other.example/a", "app.example"
                    null, null, "app.example"
                ] do
                let sent = given (getBytes url)
                Expect.equal sent.Head.Target target $"the target of {url}"
                Expect.equal (linesOf sent) [ "Host", host ] $"the host of {url}")

        testCase "a fragment is not sent, and a test can send one" (fun () ->
            for url, target, host in
                [
                    "/a#part", "/a", "app.example"
                    "/a?q=1#part", "/a?q=1", "app.example"
                    "/a#x?y", "/a", "app.example"
                    "/a#x/../y#z", "/a", "app.example"
                    "/a#", "/a", "app.example"
                    "/a%23b?q=%23", "/a%23b?q=%23", "app.example"
                    "/a%23b#part", "/a%23b", "app.example"
                    "http://other.example/a#part", "/a", "other.example"
                    "http://other.example#part", "/", "other.example"
                    "http://other.example#x/y@z:80", "/", "other.example"
                    "http://other.example?q=1#part", "/?q=1", "other.example"
                    "a#b", "a", "app.example"
                    "#b", "", "app.example"
                    "//b#c", "//b", "app.example"
                    "ftp://other.example/a#b", "ftp://other.example/a", "app.example"
                ] do
                let sent = given (getBytes url)
                Expect.equal (sent.Head.Target, linesOf sent) (target, [ "Host", host ]) url

            let answer (asSent: ServerRequest -> ServerRequest) =
                let options = {
                    Loopback.toHost "app.example" with
                        AsSent = asSent
                }

                (Loopback.transport options (hostFor (Handed())) (tableOf textRow)).SendBytes(getBytes "/b#part")
                |> Served.within
                |> _.StatusCode

            Expect.equal (answer id) 200 "the row of the path answers"

            let withFragment (sent: ServerRequest) = {
                sent with
                    Head.Target = sent.Head.Target + "#part"
            }

            Expect.equal (answer withFragment) 404 "no row answers a target that has one")

        testCase "a content is given without the blanks at its ends, and a test can send them" (fun () ->
            let lines = [
                "X", "  a  "
                "X", "\ta b\t"
                "Authorization", " \tBearer  a\tb\t "
                "Cookie", " a=1"
                "X", " \t "
                "X", ""
                "X", "\u00a0a\u000b"
                "host", " own.example\t"
                "X", null
            ]

            let bare = [
                "X", "a"
                "X", "a b"
                "Authorization", "Bearer  a\tb"
                "Cookie", "a=1"
                "X", ""
                "X", ""
                "X", "\u00a0a\u000b"
                "host", "own.example"
                "X", null
            ]

            let sent = given (HttpByteRequest.ofText (HttpRequest.get "/a" lines))
            Expect.equal (linesOf sent) bare "every line, in its order, and none added"

            let announced =
                given (HttpByteRequest.post "/a" [ "content-length", "\t3 " ] (utf8 "abc"))

            Expect.equal (linesOf announced).[1..] [ "content-length", "3" ] "a length is read without them"

            // Seen by what the table answers, so that nothing after the change can take them off unseen.
            let spaced = [ "Host", " app.example" ]

            let answer (asSent: ServerRequest -> ServerRequest) =
                let options = {
                    Loopback.toHost "app.example" with
                        AsSent = asSent
                }

                (Loopback.transport options (hostFor (Handed())) (tableOf textRow))
                    .SendBytes(HttpByteRequest.ofText (HttpRequest.get "/b" spaced))
                |> Served.within
                |> _.StatusCode

            Expect.equal (answer id) 200 "the host is a declared one"

            let asWritten (sent: ServerRequest) = {
                sent with
                    Head.Headers = [ for name, content in spaced -> { Field = name; Content = content } ]
            }

            Expect.equal (answer asWritten) 400 "and is none where a test sends it as it is")

        testCase "a Host line of the request wins, and a test can send none or two" (fun () ->
            let hosts (options: LoopbackOptions) (url: string) (lines: (string * string) list) =
                let request = HttpByteRequest.ofText (HttpRequest.get url lines)
                linesOf (givenWith options request)

            let named = Loopback.toHost "app.example"

            Expect.equal
                (hosts named "http://other.example/a" [ "X", "1"; "host", "own.example" ])
                [ "X", "1"; "host", "own.example" ]
                "over the address and over the test"

            let two = [ "Host", "app.example"; "Host", "own.example" ]
            Expect.equal (hosts named "/a" two) two "both are sent"
            Expect.equal (hosts { named with Host = None } "/a" []) [] "none is added"

            Expect.equal
                (hosts { named with Host = None } "http://other.example/a" [])
                [ "Host", "other.example" ]
                "an address still names one")

        testCase "header lines keep their order, and a body is announced after them" (fun () ->
            let lines = [ "X", "1"; "Cookie", "a"; "x", "2"; "X", "1" ]
            let sent = given (HttpByteRequest.post "/a" lines (utf8 "abc"))
            Expect.equal (linesOf sent) [ "Host", "app.example"; yield! lines; "Content-Length", "3" ] "every line"
            Expect.isFalse sent.Head.UnannouncedBody "it is announced")

        testCase "a body is announced once, and one whose line says another length is not sent" (fun () ->
            let announced (lines: (string * string) list) (body: byte[] option) =
                given {
                    HttpByteRequest.post "/a" lines [||] with
                        HttpByteRequest.Body = body
                }
                |> linesOf
                |> List.tail

            Expect.equal (announced [] None) [] "no body"
            Expect.equal (announced [] (Some [||])) [ "Content-Length", "0" ] "a body with nothing in it"

            for line in [ "content-length", "003"; "Transfer-Encoding", "chunked" ] do
                Expect.equal (announced [ line ] (Some(utf8 "abc"))) [ line ] "the client announced it"

            for content, body in
                [
                    "2", Some(utf8 "abc")
                    "4", Some(utf8 "abc")
                    "1", None
                    "+3", Some(utf8 "abc")
                ] do
                let why =
                    raised content (async { return announced [ "Content-Length", content ] body })

                Expect.isTrue (why :? ArgumentException) $"{content}: {why}")

        testCase "a body that no header announces is sent as one, and is counted" (fun () ->
            let handed = Handed()

            let table =
                tableOf [
                    {
                        route "/a" (fun _ body -> async {
                            let! length = countBody body
                            return Served.answerOf 200 (string length)
                        }) with
                            BodyBytes = 3UL
                    }
                    answering "/none" (Served.answerOf 200 "")
                ]

            let transport =
                Loopback.transport
                    {
                        Loopback.toHost "app.example" with
                            AsSent = Loopback.unannounced
                    }
                    (hostFor handed)
                    table

            let statusOf url (body: string) =
                (transport.Send(HttpRequest.post url [] body) |> Served.within).StatusCode,
                (next "record" handed.Records).Outcome

            Expect.equal (statusOf "/a" "abc") (200, ServeOutcome.Answered) "Served.within the limit"

            let isRefused reason outcome =
                match outcome with
                | ServeOutcome.Refused refused -> refused.Reason = reason
                | _ -> false

            let status, outcome = statusOf "/a" "abcd"
            Expect.equal status 413 "past it"
            Expect.isTrue (isRefused Reason.BodyPastLimit outcome) "found where it is counted"
            let status, outcome = statusOf "/none" "a"
            Expect.equal status 413 "a row that takes none"
            Expect.isTrue (isRefused Reason.BodyNotTaken outcome) "told of beside the head")

        testCase "a long body comes in pieces that share their bytes, as from a server" (fun () ->
            let body = Array.init 40000 (fun i -> byte (i % 251))
            let sent = given (HttpByteRequest.post "/a" [] body)
            Expect.equal (bodyOf sent |> List.map _.Length) [ 16384; 16384; 7232 ] "no piece is longer"
            let again = given (HttpByteRequest.post "/a" [] body)
            Expect.sequenceEqual (bodyOf again |> Array.concat) body "every byte, in order"

            let kept = given (HttpByteRequest.post "/a" [] body)
            let first = Served.within (kept.ReadPiece()) |> Option.get
            Expect.sequenceEqual (first.ToArray()) body.[..16383] "the first piece while it is the last one read"
            Served.within (kept.ReadPiece()) |> ignore
            Expect.sequenceEqual (first.ToArray()) body.[16384..32767] "one that was kept holds the next")

        testCase "a client that sends again is counted by the flood stage once for each attempt" (fun () ->
            let mutable counted = 0
            let limit = { Requests = 2u; WindowSeconds = 60u }

            let row: Row<string> = {
                Kind =
                    Kind.Raw {
                        Methods = Set.singleton Method.Get
                        Pattern = Result.defaultWith (failtestf "%A") (Pattern.read "/a")
                    }
                Requirement = Requirement.Public "a test calls it"
                Limits = {
                    BodyBytes = 0UL
                    Flood = Some limit
                    TimeMilliseconds = 1000u
                }
                Exposure = {
                    SchemaVersions = []
                    DevelopmentOnly = false
                }
            }

            let served =
                [
                    RowBinding.create HandlerForm.Raw row.Kind (fun _ _ -> async.Return(Served.answerOf 200 "at last"))
                ]
                |> ServedSurface.bind (
                    validated "one row" {
                        Rows = [ row ]
                        ReservedPrefixes = []
                    }
                )
                |> Result.defaultWith (failtestf "%A")

            let handed = Handed()

            let host = {
                hostFor handed with
                    Stages = {
                        (hostFor handed).Stages with
                            // The window ends after the third request.
                            IsWithinFloodLimit =
                                fun _ _ _ asked -> async {
                                    Expect.equal asked limit "the limit of the row"
                                    counted <- counted + 1
                                    return counted > 3
                                }
                    }
            }

            let waited = ResizeArray()

            let retry: RetryHost = {
                Clock = fun () -> TimeSpan.Zero
                Sleep =
                    fun wait -> async {
                        waited.Add wait
                        return true
                    }
                Jitter = fun () -> 0.0
                IsCancelled = fun () -> false
            }

            let policy = {
                RetryPolicy.defaults with
                    MaxAttempts = 5
            }

            let transport = Loopback.transport (Loopback.toHost "app.example") host served

            match
                HttpCall.send retry policy transport (HttpCall.ofRequest (HttpRequest.get "/a" []))
                |> Served.within
            with
            | Ok response -> Expect.equal response.Body "at last" "the fourth attempt is served"
            | Error failure -> failtestf "%A" failure

            Expect.equal (counted, waited.Count) (4, 3) "four attempts, and a wait between each"

            let outcomes = [
                for _ in 1..4 ->
                    match (next "record" handed.Records).Outcome with
                    | ServeOutcome.Refused refused -> Some refused.Reason
                    | _ -> None
            ]

            Expect.equal
                (List.countBy id outcomes |> set)
                (set [ Some Reason.FloodLimitReached, 3; None, 1 ])
                "each attempt is noted")
    ]
