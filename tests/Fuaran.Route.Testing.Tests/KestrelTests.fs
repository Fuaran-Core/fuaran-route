// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Loopback.Kestrel`: the same tables, asked for the same through the loopback and over a socket of Kestrel.
module Fuaran.Route.Testing.Tests.KestrelTests

open System
open Expecto
open Fuaran.Route
open Fuaran.Route.Testing
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.AspNetCore.Tests.Wire
open Fuaran.Route.Testing.Tests.InProcess
open Fuaran.Transport
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core

/// The lines Kestrel adds that the loopback does not.
let private isKestrelsAlone (header: HeaderField) =
    List.exists (fun name -> sameName name header) [ "Date"; "Server"; "Transfer-Encoding" ]

/// A response as a client has it. The order between names is a server's own.
type private Seen = {
    Status: int
    Lines: (string * string) list
    Body: string
    IsWhole: bool
}

let private seen (status: int) (headers: (string * string) list) (body: string) (isWhole: bool) : Seen = {
    Status = status
    Lines = headers |> List.sortBy fst
    Body = body
    IsWhole = isWhole
}

/// What a client is answered over a socket, or none where the connection ended with no response.
let private overKestrel (running: Application) (method: string) (target: string) : Seen option =
    use connection = new Connection(running.Port)
    connection.Send(request method target [])

    connection.ReadTo method
    |> Option.map (fun came ->
        seen
            came.Status
            [
                for header in came.Headers do
                    if not (isKestrelsAlone header) then
                        header.Field, header.Content
            ]
            came.Body
            came.IsWhole)

let private inProcess (transport: IHttpTransport) (method: string) (target: string) : Seen option =
    async {
        let! stream =
            transport.StreamBytes {
                getBytes target with
                    HttpByteRequest.Method = method
            }

        let rec next (read: string) = async {
            match! Async.Catch(stream.Next()) with
            | Choice1Of2(Some piece) -> return! next (read + Served.textOf (ReadOnlyMemory piece))
            | Choice1Of2 None -> return read, true
            | Choice2Of2 _ -> return read, false
        }

        let! body, isWhole = next ""
        return Some(seen stream.StatusCode stream.Headers body isWhole)
    }
    |> Served.within

/// The responses to `HEAD` that never reach a client of Kestrel: the adapter says the length of the bytes that the handler
/// gave, and the server lets a response with one of these statuses have none. The loopback answers the status alone.
let private unansweredByKestrel = [ "/whole-204", 204; "/whole-205", 205 ]

/// The header line that never reaches a client of Kestrel: the adapter leaves out an empty content, unless a line of the
/// same name was written before it. The loopback gives the line.
let private unwrittenByKestrel = "/ends", ("X-Empty", "")

let tests =
    testList "Loopback.Kestrel" [
        testCase "every serving of the corpus is answered alike by Kestrel and by the loopback, or is named" (fun () ->
            // Every name for which each side served a request and answered it.
            let kestrel = ResizeArray()
            let loopback = ResizeArray()
            let mutable servers = 0

            let onKestrel: OverSocket.Start<string, string, string> =
                fun host served ->
                    servers <- servers + 1
                    mounted (options ()) host served

            let ask (answered: ResizeArray<string>) name library case =
                let found: Served.Found<string, string> = Served.serve library case

                if found.Status > 0 then
                    answered.Add name

                found

            for vector in Corpus.servings.Value do
                let case =
                    Surface.validate RawRows.Allowed vector.Surface
                    |> Result.defaultWith (failtestf "%s: %A" vector.Name)
                    |> vector.Case

                match OverSocket.saidOtherwise.TryFind vector.Name with
                | None ->
                    Expect.equal
                        (ask loopback vector.Name asClient case |> OverSocket.comparable)
                        (ask kestrel vector.Name (OverSocket.library onKestrel) case
                         |> OverSocket.comparable)
                        vector.Name
                | Some(status, body) ->
                    Expect.equal (ask loopback vector.Name (exactly _.Target) case) vector.Expected vector.Name

                    if status.IsSome then
                        let found = ask kestrel vector.Name (OverSocket.library onKestrel) case
                        Expect.equal (Some found.Status, found.Body) (status, body) vector.Name

            let named = [
                for vector in Corpus.servings.Value do
                    vector.Name
            ]

            let unanswered =
                OverSocket.saidOtherwise |> Map.filter (fun _ (status, _) -> status.IsNone)

            Expect.equal (named.Length, loopback.Count, kestrel.Count) (30, 30, 29) "what each side answered"
            Expect.equal servers 29 "each answer of Kestrel is that of a server started for it"
            Expect.sequenceEqual loopback named "the loopback answered every one"

            Expect.sequenceEqual
                kestrel
                (named |> List.filter (unanswered.ContainsKey >> not))
                "and Kestrel every one but the one that it can only wait for")

        testCase "a response reaches a client of the loopback as it reaches one of Kestrel" (fun () ->
            let mutable runs = 0

            let pushed (status: int) (texts: string list) =
                pushing status (fun send -> async {
                    Threading.Interlocked.Increment(&runs) |> ignore
                    do! pieces (List.map utf8 texts) send
                })

            let withLines (lines: (string * string) list) (response: Response) = {
                response with
                    Headers = [ for name, content in lines -> { Field = name; Content = content } ]
            }

            let framing = [
                "Content-Length", "1"
                "transfer-encoding", "gzip"
                "Connection", "close"
                "X-Kept", "1"
            ]

            let responses = [
                "/whole", Served.answerOf 200 "whole"
                "/none", Served.answerOf 200 ""
                "/made",
                Served.answerOf 201 "made"
                |> withLines [ "Set-Cookie", "a=1"; "X-One", "1"; "Set-Cookie", "b" ]
                "/framed", Served.answerOf 200 "whole" |> withLines framing
                "/pushed-framed", pushed 200 [ "a"; "b" ] |> withLines framing
                "/pushed", pushed 200 [ ""; "one"; ""; "two"; "" ]
                "/ends",
                Served.answerOf 200 "whole"
                |> withLines [
                    unwrittenByKestrel |> snd
                    "X-Ends", "  a  "
                    "X-Ends", ""
                    "X-Ends", "\ta b "
                    "X-Spaces", " \t "
                ]
                "/pushed-404", pushed 404 [ "why" ]
                for status in [ 204; 205; 304 ] do
                    $"/whole-{status}", Served.answerOf status "whole"
                    $"/pushed-{status}", pushed status [ "one" ]
            ]

            let table = tableOf [ for path, response in responses -> answering path response ]

            use running = mounted (options ()) (hostOf (Handed())) table

            let transport =
                transportOver (Handed()) [ for path, response in responses -> answering path response ]

            let mutable compared = 0

            let runsOf (ask: unit -> Seen option) =
                let before = Threading.Volatile.Read &runs
                let answer = ask ()
                answer, Threading.Volatile.Read &runs - before

            for path in "/missing" :: List.map fst responses do
                for method in [ "GET"; "HEAD"; "DELETE" ] do
                    let kestrel = runsOf (fun () -> overKestrel running method path)
                    let loopback = runsOf (fun () -> inProcess transport method path)

                    match List.tryFind (fst >> (=) path) unansweredByKestrel with
                    | Some(_, status) when method = "HEAD" ->
                        Expect.equal kestrel (None, 0) $"{method} {path} is not answered over the socket"
                        Expect.equal loopback (Some(seen status [] "" true), 0) $"{method} {path}"
                    | _ when path = fst unwrittenByKestrel && method <> "DELETE" ->
                        let answer, _ = kestrel
                        let lines = (Option.get answer).Lines
                        let unwritten = snd unwrittenByKestrel
                        Expect.isFalse (List.contains unwritten lines) $"{method} {path}: the line is not written"

                        Expect.equal
                            (fst loopback)
                            (Some {
                                answer.Value with
                                    Lines = unwritten :: lines |> List.sortBy fst
                            })
                            $"{method} {path}: and is all that differs"
                    | _ ->
                        Expect.isSome (fst kestrel) $"{method} {path} is answered over the socket"
                        Expect.equal loopback kestrel $"{method} {path}"

                    compared <- compared + 1

            Expect.equal compared 45 "each path under each method"

            Expect.equal
                (Threading.Volatile.Read &runs)
                6
                "a function ran for the three that have a body, once on each side")

        testCase "a content comes without the spaces at its ends, as a client of the base library reads it" (fun () ->
            // `Wire` takes them off itself, so what it reads says nothing of what a client does.
            let contents = [ "  a  "; "\ta b\t"; "a"; " \t "; "\"  a  \"" ]

            let spaced =
                answering "/a" {
                    Served.answerOf 200 "whole" with
                        Headers = [ for content in contents -> { Field = "X-S"; Content = content } ]
                }

            use running = mounted (options ()) (hostOf (Handed())) (tableOf [ spaced ])
            use client = new Net.Http.HttpClient()

            use message =
                new Net.Http.HttpRequestMessage(Net.Http.HttpMethod.Get, $"http://127.0.0.1:{running.Port}/a")

            message.Headers.Host <- "app.example"
            use answer = client.SendAsync message |> Async.AwaitTask |> Served.within
            let read = List.ofSeq answer.Headers.NonValidated.["X-S"]
            Expect.equal read [ "a"; "a b"; "a"; ""; "\"  a  \"" ] "what a client reads of what Kestrel wrote"

            let given =
                (transportOver (Handed()) [ spaced ]).SendBytes(getBytes "/a") |> Served.within

            Expect.equal
                [
                    for name, content in given.Headers do
                        if name = "X-S" then
                            content
                ]
                read
                "and of the loopback")

        testCase
            "the table is handed a content of a request without the blanks at its ends, as Kestrel hands it over"
            (fun () ->
                /// A host that keeps the head of each request that it is asked about.
                let keeping (host: ServeHost<string, string, string>) =
                    let kept = Collections.Concurrent.ConcurrentQueue<RequestHead>()

                    let identify (head: RequestHead) =
                        kept.Enqueue head
                        host.Stages.Identify head

                    let take () =
                        match kept.TryDequeue() with
                        | true, head -> Some head
                        | _ -> None

                    {
                        host with
                            Stages = { host.Stages with Identify = identify }
                    },
                    take

                let table =
                    tableOf [
                        {
                            route "/a" (fun _ _ -> async.Return(Served.answerOf 200 "a")) with
                                BodyBytes = 3UL
                        }
                    ]

                let atKestrel, atLoopback = Handed(), Handed()
                let kestrelHost, ofKestrel = keeping (hostOf atKestrel)
                let loopbackHost, ofLoopback = keeping (hostFor atLoopback)
                use running = mounted (options ()) kestrelHost table

                let transport =
                    Loopback.transport (Loopback.toHost "app.example") loopbackHost table

                let handedOver (name: string) (head: RequestHead option) =
                    head |> Option.map (fun head -> contentsOf name head.Headers)

                /// The line, with those that the request needs beside it.
                let linesWith (name: string) (content: string) = [
                    for needed, usual in [ "Host", "app.example"; "Content-Length", "3" ] do
                        if needed <> name then
                            needed, usual

                    name, content
                ]

                /// The bytes are written here, since a client could take the blanks off before it sends them.
                let sendRaw (name: string) (content: string) =
                    use connection = new Connection(running.Port)

                    let lines =
                        [ for name, content in linesWith name content -> $"{name}:{content}\r\n" ]
                        |> String.concat ""

                    connection.Send $"POST /a HTTP/1.1\r\n{lines}\r\nabc"
                    (connection.Read() |> Option.get).Status, handedOver name (ofKestrel ())

                let sendInProcess (name: string) (content: string) =
                    let answer =
                        HttpByteRequest.post "/a" (linesWith name content) (utf8 "abc")
                        |> transport.SendBytes
                        |> Served.within

                    answer.StatusCode, handedOver name (ofLoopback ())

                // The server refuses this itself. Here it reaches the table, which refuses it too.
                for content in [ "app example"; "app.example\tb" ] do
                    Expect.equal (sendRaw "Host" content) (400, None) "a blank inside a host, over the socket"
                    Expect.equal (sendInProcess "Host" content) (400, None) "and through the loopback"
                    next "record" atLoopback.Records |> ignore

                let contents = [
                    "  a  ", "a"
                    "\ta\t", "a"
                    " \t a \t ", "a"
                    "   ", ""
                    "\t", ""
                    "", ""
                    "a  b", "a  b"
                    "a\tb", "a\tb"
                ]

                let requests = [
                    for name in [ "X-Any"; "Authorization"; "Cookie" ] do
                        for content, read in contents do
                            name, content, (200, Some [ read ])

                    for content in [ " app.example "; "\tapp.example\t" ] do
                        "Host", content, (200, Some [ "app.example" ])

                    // None of these is declared, so the table refuses each before anybody is identified.
                    for content in [ "  a  "; "   "; "\t"; "" ] do
                        "Host", content, (400, None)

                    for content in [ " 3 "; "\t3\t" ] do
                        "Content-Length", content, (200, Some [ "3" ])
                ]

                for name, content, expected in requests do
                    let what = $"%s{name}: %A{content}"
                    Expect.equal (sendRaw name content) expected $"{what}, over the socket"
                    Expect.equal (sendInProcess name content) expected $"{what}, through the loopback"

                    Expect.equal
                        (next "record" atLoopback.Records).Outcome
                        (next "record" atKestrel.Records).Outcome
                        $"{what}, as it is noted"

                Expect.equal atKestrel.Records.Count 0 "the table was not asked what the server refused")

        testCase "an address with a fragment is sent as a client of the base library sends it" (fun () ->
            /// Answers the target of the request line, as it came.
            let echo (context: HttpContext) : Threading.Tasks.Task =
                context.Response.WriteAsync((context.Features.Get<IHttpRequestFeature>()).RawTarget)

            use running =
                startWith HttpProtocols.Http1 ignore (fun app -> app.Run(RequestDelegate echo))

            let address = $"http://127.0.0.1:{running.Port}"
            use client = new Net.Http.HttpClient(BaseAddress = Uri address)

            for url, target in
                [
                    "/a#part", "/a"
                    "/a?q=1#part", "/a?q=1"
                    "/a#x?y", "/a"
                    "/a#", "/a"
                    "/a%23b?q=%23#part", "/a%23b?q=%23"
                    address + "/a#part", "/a"
                    address + "/a#x?y", "/a"
                    address + "#part", "/"
                    address + "?q=1#part", "/?q=1"
                ] do
                let sent: string = client.GetStringAsync url |> Async.AwaitTask |> Served.within
                Expect.equal sent target $"{url}, on the wire"
                Expect.equal (RequestTests.given (getBytes url)).Head.Target sent $"{url}, through the loopback")

        testCase
            "a pushed body that raises is cut off after what was read, over a socket and through the loopback"
            (fun () ->
                let isRead = Signal()

                let failing =
                    answering
                        "/a"
                        (pushing 200 (fun send -> async {
                            do! pieces [ utf8 "one" ] send
                            do! isRead.Wait()
                            failwith "the store went away"
                        }))

                use running = mounted (options ()) (hostOf (Handed())) (tableOf [ failing ])
                use connection = new Connection(running.Port)
                connection.Send(get "/a")
                Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "Kestrel has begun it"

                let stream =
                    (transportOver (Handed()) [ failing ]).StreamBytes(getBytes "/a")
                    |> Served.within

                Expect.equal stream.StatusCode 200 "and so has the loopback"
                Expect.equal (connection.ReadChunk()) (Some "one") "a piece over the socket"
                Expect.equal (Served.within (stream.Next())) (Some(utf8 "one")) "and through the loopback"
                isRead.Set()
                Expect.equal (connection.ReadChunk()) None "the socket has no end of the body"
                Expect.isTrue (raised "the loopback" (stream.Next()) :? IO.IOException) "and the loopback has none")

        testCase "a header line that Kestrel does not write fails the request through the loopback too" (fun () ->
            let route = {
                route "/{code:integer}" (fun admission _ ->
                    let code = int admission.Matched.Captures.Head.Value

                    async.Return {
                        Served.answerOf 200 "written" with
                            Headers = [
                                {
                                    Field = "X-Code"
                                    Content = $"a{char code}b"
                                }
                            ]
                    }) with
                    BodyBytes = 0UL
            }

            use running = mounted (options ()) (hostOf (Handed())) (tableOf [ route ])
            let handed = Handed()
            let transport = transportOver handed [ route ]
            let mutable written = 0

            for code in [ 0..300 ] @ [ 0x20AC; 0xD83D; 0xFFFF ] do
                let kestrel = overKestrel running "GET" $"/{code}"
                Expect.isSome kestrel "it is answered over the socket"
                Expect.equal (inProcess transport "GET" $"/{code}") kestrel $"a line with U+%04X{code}"

                if kestrel.Value.Status = 200 then
                    written <- written + 1
                else
                    next "failure" handed.Failures |> ignore

            Expect.equal written 96 "a tab, and what can be printed of ASCII")
    ]
