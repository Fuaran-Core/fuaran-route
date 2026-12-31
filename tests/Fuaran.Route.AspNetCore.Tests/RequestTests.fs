// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Adapter.Request`: what the adapter hands the decision, over a real socket. The corpus's requests are sent
/// as bytes, and each that the server answers itself is named here.
module Fuaran.Route.AspNetCore.Tests.RequestTests

open System
open System.Collections.Generic
open System.Net.Http
open System.Threading
open Expecto
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.AspNetCore.Tests.Wire
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection

(* ---- the corpus of heads ---- *)

/// How a request ended, as the corpus says it: the row that served it with its captures, or the refusal.
type private Ended = Result<Observed.Matched, Refused>

/// One request that was sent: whether it came past the server, with which target, and what then became of it.
type private Sent = {
    Arrived: string option
    /// The request the handler was given, where one ran.
    Served: RequestHead option
    Ended: Ended option
    Status: int option
}

/// Note the target of each request as it comes past the server, before the adapter.
let private noteTarget (targets: Queue<string>) (app: IApplicationBuilder) =
    app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
        targets.Enqueue(context.Features.Get<IHttpRequestFeature>().RawTarget)
        rest.Invoke context)
    |> ignore

/// Send every request of a vector with `send`, to an application whose rows each answer 200.
let private sendAll
    (protocols: HttpProtocols)
    (send: int -> RequestHead -> int option)
    (vector: Corpus.HeadVector)
    : Sent list =
    let surface =
        Surface.validate RawRows.Allowed vector.Surface
        |> Result.defaultWith (failtestf "%s: %A" vector.Name)

    let handed = Handed()
    let targets = Queue()
    let mutable served = None

    let table =
        Served.bindAll surface (fun _ _ -> async.Return true) (fun _ admission _ -> async {
            served <- Some admission.Matched
            return Served.answerOf 200 ""
        })

    let host = {
        hostOf handed with
            Rules = vector.Rules
            Stages = {
                (hostOf handed).Stages with
                    Identify = fun _ -> async.Return(Identity.Identified "ann")
            }
    }

    use running =
        startWith protocols ignore (fun app ->
            noteTarget targets app
            Adapter.mount (options ()) host table app)

    [
        for request, _ in vector.Requests do
            served <- None
            let status = send running.Port request

            let arrived =
                match targets.TryDequeue() with
                | true, target -> Some target
                | _ -> None

            {
                Arrived = arrived
                Served = served |> Option.map _.Request
                Ended =
                    arrived
                    |> Option.map (fun _ ->
                        match (next "record" handed.Records).Outcome, served with
                        | ServeOutcome.Refused refused, _ -> Error refused
                        | _, Some matched -> Ok(Observed.matched surface matched)
                        | outcome, None -> failtestf "%A, and no handler ran" outcome)
                Status = status
            }
    ]

let private orEmpty (text: string) = if isNull text then "" else text

/// The bytes of a request's head, with nothing added.
let private overHttp1 (port: int) (request: RequestHead) : int option =
    use connection = new Connection(port)
    let method = orEmpty request.Method

    connection.Send(
        requestOf method (orEmpty request.Target) [
            for header in request.Headers -> orEmpty header.Field, orEmpty header.Content
        ]
    )

    connection.ReadTo method |> Option.map _.Status

/// The fields of a request in HTTP/2, where the authority stands in the place of the `Host` line.
let private overHttp2 (port: int) (request: RequestHead) : int option =
    match Http2Wire.send port (Http2Wire.getOf (orEmpty request.Target)) with
    | Http2Wire.Became.Answered -> Some 0
    | Http2Wire.Became.Reset -> None

let private isOfTarget (reason: Reason) =
    match reason with
    | Reason.NotOriginForm
    | Reason.EncodedSlash
    | Reason.DotSegment
    | Reason.Backslash
    | Reason.Nul
    | Reason.OverlongEncoding
    | Reason.MalformedEncoding -> true
    | _ -> false

let private isHostile (_: RequestHead, expected: Ended) =
    match expected with
    | Error refused -> isOfTarget refused.Reason
    | Ok _ -> false

/// The requests of the corpus that `isSent` picks, each with what is expected of it and what became of it.
let private sendCorpus protocols send (isSent: RequestHead * Ended -> bool) : ((RequestHead * Ended) * Sent) list =
    Corpus.heads.Value
    |> List.collect (fun vector ->
        let vector = {
            vector with
                Requests = List.filter isSent vector.Requests
        }

        List.zip vector.Requests (sendAll protocols send vector))

/// A body that no header announces cannot be sent in HTTP/1.1.
let private sent =
    lazy sendCorpus HttpProtocols.Http1 overHttp1 (fst >> _.UnannouncedBody >> not)

/// The hostile targets that Kestrel answers itself over HTTP/1.1, before any code of the adapter runs. The last has a
/// path the head step refuses, and is refused by the server because its request has no `Host` line.
let private refusedByServer: (Reason * string) list = [
    Reason.NotOriginForm, "https://other.example/"
    Reason.NotOriginForm, "*"
    Reason.NotOriginForm, "app.example:443"
    Reason.NotOriginForm, ""
    Reason.NotOriginForm, "files/a"
    Reason.NotOriginForm, "?a=1"
    Reason.NotOriginForm, null
    Reason.NotOriginForm, "\\files\\a"
    Reason.Nul, "/files/a\000b"
    Reason.Nul, "/files/a%00b"
    Reason.Nul, "/files/a.png%00.html"
    Reason.Nul, "/files/a?b=\000"
    Reason.DotSegment, "/a/../b"
]

/// The ones it answers itself over HTTP/2. Every target that does not begin with `/` is among them. The path with no
/// `Host` line is not: in HTTP/2 the authority gives the host.
let private refusedByServerInHttp2: (Reason * string) list =
    [
        Reason.NotOriginForm, "http://app.example/files/a"
        Reason.NotOriginForm, "http://app.example/a%2Fb"
    ]
    @ List.filter (fst >> (<>) Reason.DotSegment) refusedByServer

/// Hold each hostile target that arrives to the corpus, and the ones that do not to the names.
let private holdHostile (named: (Reason * string) list) (sent: ((RequestHead * Ended) * Sent) list) =
    let hostile = sent |> List.filter (fst >> isHostile)
    Expect.equal hostile.Length 62 "every hostile target of the corpus is sent"

    let stopped =
        hostile
        |> List.choose (fun ((head, expected), sent) ->
            match sent.Arrived, expected with
            | None, Error refused -> Some(refused.Reason, head.Target)
            | _ -> None)

    Expect.equal (set stopped) (set named) "the server refuses the targets that are named, and no other"
    Expect.hasLength stopped named.Length "each once"

    for (head, expected), sent in hostile do
        match sent.Arrived with
        | None -> Expect.notEqual sent.Status (Some 200) $"%A{head.Target}: the server serves none of them"
        | Some target ->
            Expect.equal target head.Target "the target comes past the server as it was sent"
            Expect.equal sent.Ended (Some expected) $"%A{head.Target} is refused by the head step, as the corpus says"

/// What a request of the corpus is called here: its method, its target and its header lines.
let private nameOf (head: RequestHead) =
    let lines =
        head.Headers
        |> List.map (fun header -> $"{orEmpty header.Field}: {orEmpty header.Content}")

    String.concat " | " (orEmpty head.Method + " " + orEmpty head.Target :: lines)

/// The other requests of the corpus that the server answers itself: those with no `Host` line or more than one, a host
/// or a method or a target that HTTP does not write so, and a body whose length is not one number.
let private othersRefusedByServer = [
    "GET /"
    "GET /"
    "GET / | Host: app.example, app.example"
    "GET / | Host: app.example | Host: app.example"
    "GET / | Host: app.example | host: other.example"
    "GET / | X-Host: app.example"
    "GET / | : app.example"
    "GET /nothing"
    "POST /"
    " /orders/1 | Host: app.example"
    "GET /a#b | Host: app.example"
    "GET /a?b#c | Host: app.example"
    "POST /none | Host: app.example | Content-Length: 0 | Content-Length: 0"
    "POST /none | Host: app.example | Content-Length: -1"
    "POST /none | Host: app.example | Content-Length: "
    "POST /none | Host: app.example | Content-Length: "
    "POST /none | Host: app.example | Content-Length: 0, 0"
    "POST /none | Host: app.example | Content-Length: 0 | Content-Length: 5"
    "POST /none | Host: app.example | Content-Length: 99999999999999999999999999999999"
    "POST /none | Host: app.example | Content-Length: 0x0"
    "POST /none | Host: app.example | transfer-encoding: identity"
    "POST /none | Host: app.example | Transfer-Encoding: "
    "POST /some | Host: app.example | Content-Length: -7"
]

/// The requests whose header the server reads as another text than was sent. The space before a content is no part of
/// it in HTTP, and the server hands over the number a length says.
let private readOtherwise = [
    "GET / | Host:  app.example"
    "POST /none | Host: app.example | Content-Length:  0"
    "POST /none | Host: app.example | Content-Length: +0"
]

/// The lines of each name, in the order they have within it, whatever the order of the names.
let private linesByName (headers: HeaderField list) =
    headers
    |> List.map (fun header -> (orEmpty header.Field).ToLowerInvariant(), orEmpty header.Content)
    |> List.groupBy fst
    |> List.map (fun (name, lines) -> name, List.map snd lines)
    |> List.sortBy fst

(* ---- requests written here ---- *)

/// A row that takes a body of ten bytes and answers how many came.
let private counting (path: string) (bodyBytes: uint64) : Route = {
    Path = path
    BodyBytes = bodyBytes
    Handler =
        fun _ body -> async {
            let! count = countBody body
            return Served.answerOf 200 (string count)
        }
}

/// A row that answers its request: the head the handler was given, in `given`.
let private showing (path: string) (bodyBytes: uint64) (given: Queue<RequestHead>) : Route = {
    Path = path
    BodyBytes = bodyBytes
    Handler =
        fun admission _ ->
            given.Enqueue admission.Matched.Request
            async.Return(Served.answerOf 200 "")
}

let private statusOf (came: Came option) = came |> Option.map _.Status

let private refusedFor (record: ServeRecord<string>) =
    match record.Outcome with
    | ServeOutcome.Refused refused -> Some refused.Reason
    | ServeOutcome.Answered
    | ServeOutcome.Cancelled -> None

/// Content of a length its client does not know, so no header announces it.
type private Unannounced(text: string) =
    inherit HttpContent()

    override _.SerializeToStreamAsync(stream, _) =
        stream.WriteAsync(Text.Encoding.UTF8.GetBytes text).AsTask()

    override _.TryComputeLength(length) =
        length <- 0L
        false

(* ---- the servings of the corpus ---- *)

/// The servings HTTP/1.1 cannot say, each with what is answered in their place. A body is always announced in it, so a
/// row that takes none refuses it by its header. A body that is shorter than its header says is one that was cut off, and
/// what comes after the length it says is another request.
let private saidOtherwise: Map<string, int option * string> =
    Map [
        "a header told of a longer body, which decides nothing", (None, "")
        "a header told of a shorter body, which is counted all the same", (Some 200, "a")
        "a row that takes no body, and one byte that no header told of", (Some 413, "")
    ]

/// A server that has this table mounted, for `OverSocket.library`.
let private onKestrel: OverSocket.Start<string, string, string> =
    fun host served -> mounted (options ()) host served

/// What can be compared of a serving over a socket. A body arrives in pieces of the server's own, so its text is compared
/// as one, and how much of a body past the limit was handed on before the piece that went past it is not compared.
let private comparable (found: Served.Found<string, string>) =
    let isPastLimit =
        match found.Noted.Outcome with
        | ServeOutcome.Refused refused -> refused.Reason = Reason.BodyPastLimit
        | _ -> false

    {
        found with
            Ran =
                found.Ran
                |> Option.map (fun ran -> {
                    ran with
                        Read = if isPastLimit then [] else [ String.concat "" ran.Read ]
                })
    }

let tests =
    testList "Adapter.Request" [
        testCase
            "every hostile target of the corpus is refused as the corpus says, or is named as one the server refuses"
            (fun () -> holdHostile refusedByServer sent.Value)

        testCase "over HTTP/2 every hostile target is refused as the corpus says, or by the server and named" (fun () ->
            sendCorpus HttpProtocols.Http2 overHttp2 isHostile
            |> holdHostile refusedByServerInHttp2)

        testCase "every other request of the corpus is answered as it says, or is named" (fun () ->
            let others = sent.Value |> List.filter (fst >> isHostile >> not)

            let stopped =
                others
                |> List.filter (fun (_, sent) -> sent.Arrived.IsNone)
                |> List.map (fst >> fst >> nameOf)

            Expect.equal (List.sort stopped) (List.sort othersRefusedByServer) "the server refuses the named ones"

            for (head, expected), sent in others do
                if sent.Arrived.IsSome then
                    if List.contains (nameOf head) readOtherwise then
                        Expect.isTrue (sent.Ended |> Option.exists _.IsOk) $"{nameOf head} is served"
                        Expect.isError expected "and the corpus refuses the text that was sent"
                    else
                        Expect.equal sent.Ended (Some expected) (nameOf head))

        testCase "what the handler is given is the request that was sent" (fun () ->
            let given =
                sent.Value
                |> List.choose (fun ((head, _), sent) -> sent.Served |> Option.map (fun given -> head, given))
                |> List.filter (fun (head, _) -> not (List.contains (nameOf head) readOtherwise))

            Expect.isGreaterThan given.Length 50 "many are served"

            for head, given in given do
                Expect.equal given.Method head.Method "the method"
                Expect.equal given.Target head.Target "the target"
                Expect.isFalse given.UnannouncedBody "every body here has a header"

                if nameOf head = "POST /none | Host: app.example | content-length: 000" then
                    Expect.equal (contentsOf "Content-Length" given.Headers) [ "0" ] "the number the length says"
                else
                    Expect.equal (linesByName given.Headers) (linesByName head.Headers) (nameOf head))

        testCase "lines of one name keep their order, and a repeated line is given more than once" (fun () ->
            let given = Queue()

            use running =
                mounted (options ()) (hostOf (Handed())) (tableOf [ showing "/a" 0UL given ])

            let lines = [ "X-B", "1"; "Accept", "x"; "x-a", "1"; "X-B", "2"; "x-b", "1"; "Accept", "y" ]
            let came = exchange running.Port (request "GET" "/a" lines)
            Expect.equal (statusOf came) (Some 200) "it is served"

            Expect.equal
                (linesByName (given.Dequeue()).Headers)
                [
                    "accept", [ "x"; "y" ]
                    "host", [ "app.example" ]
                    "x-a", [ "1" ]
                    "x-b", [ "1"; "2"; "1" ]
                ]
                "every line, in order within its name")

        testCase
            "a request with no host or with two is refused by the server, and in HTTP/1.0 by the head step"
            (fun () ->
                let handed = Handed()
                let targets = Queue()

                use running =
                    startWith HttpProtocols.Http1 ignore (fun app ->
                        noteTarget targets app
                        Adapter.mount (options ()) (hostOf handed) (tableOf [ counting "/a" 0UL ]) app)

                for headers in [ []; [ "Host", "app.example"; "Host", "app.example" ] ] do
                    let came = exchange running.Port (requestOf "GET" "/a" headers)
                    Expect.equal (statusOf came) (Some 400) "the server answers it"
                    Expect.isEmpty targets "and it does not arrive"

                for target, reason in [ "/a", Reason.HostNotDeclared; "/a/../b", Reason.DotSegment ] do
                    let came = exchange running.Port $"GET {target} HTTP/1.0\r\n\r\n"
                    Expect.equal (statusOf came) (Some 400) "HTTP/1.0 needs no host, and the application does"
                    Expect.equal (targets.Dequeue()) target "it arrives"
                    Expect.equal (refusedFor (next "record" handed.Records)) (Some reason) "the head step refuses it")

        testCase "a target of another form that comes past the server is refused by the head step" (fun () ->
            let arrive =
                set [
                    HttpProtocols.Http1, "http"
                    HttpProtocols.Http1, "https"
                    HttpProtocols.Http1, "CONNECT"
                ]

            for protocol in [ HttpProtocols.Http1; HttpProtocols.Http2 ] do
                let handed = Handed()
                let targets = Queue()

                use running =
                    startWith protocol ignore (fun app ->
                        noteTarget targets app
                        Adapter.mount (options ()) (hostOf handed) (tableOf [ counting "/a" 0UL ]) app)

                for named, method, target in
                    [
                        "http", "GET", "http://app.example/a"
                        "https", "GET", "https://app.example/a"
                        "other host", "GET", "http://other.example/a"
                        "CONNECT", "CONNECT", "app.example"
                        "OPTIONS", "OPTIONS", "*"
                        "space", "GET", "/a b"
                    ] do
                    if protocol = HttpProtocols.Http1 then
                        exchange running.Port (request method target []) |> ignore
                    else
                        (":method", method) :: List.tail (Http2Wire.getOf target)
                        |> Http2Wire.send running.Port
                        |> ignore

                    let comes =
                        named = "OPTIONS"
                        || arrive.Contains(protocol, named)
                        || (named = "space" && protocol = HttpProtocols.Http2)

                    Expect.equal
                        (List.ofSeq targets)
                        (if comes then [ target ] else [])
                        $"{protocol} {method} {target}"

                    targets.Clear()

                    if comes then
                        let reason =
                            if named = "space" then
                                Reason.NoRow
                            else
                                Reason.NotOriginForm

                        Expect.equal (refusedFor (next "record" handed.Records)) (Some reason) target)

        testCase "a path that something in front rewrites is not the path that is decided" (fun () ->
            let given = Queue()

            use running =
                startWith HttpProtocols.Http1 ignore (fun app ->
                    app.UsePathBase "/base" |> ignore

                    app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
                        context.Request.Path <- PathString "/secret"
                        context.Request.QueryString <- QueryString "?rewritten"
                        rest.Invoke context)
                    |> ignore

                    let table = tableOf [ showing "/base/a" 0UL given; showing "/secret" 0UL (Queue()) ]
                    Adapter.mount (options ()) (hostOf (Handed())) table app)

            Expect.equal (statusOf (exchange running.Port (get "/base/a?q=%2F"))) (Some 200) "the row of the target"
            Expect.equal (given.Dequeue()).Target "/base/a?q=%2F" "the target as it was sent")

        testCase "a request that announces its body twice is still one that announces it" (fun () ->
            let given = Queue()
            let handed = Handed()

            use running =
                mounted (options ()) (hostOf handed) (tableOf [ showing "/some" 10UL given; counting "/none" 0UL ])

            let twice = [ "Content-Length", "1"; "Transfer-Encoding", "chunked" ]

            let came =
                exchange running.Port (request "POST" "/none" twice + "1\r\na\r\n0\r\n\r\n")

            Expect.equal (statusOf came) (Some 413) "a row that takes no body refuses it"
            Expect.equal (refusedFor (next "record" handed.Records)) (Some Reason.BodyNotTaken) "by its header"

            exchange running.Port (request "POST" "/some" twice + "1\r\na\r\n0\r\n\r\n")
            |> ignore

            let given = given.Dequeue()

            Expect.equal
                (linesByName given.Headers)
                [
                    "host", [ "app.example" ]
                    "transfer-encoding", [ "chunked" ]
                    "x-content-length", [ "1" ]
                ]
                "the server hands the length over under another name"

            Expect.isFalse given.UnannouncedBody "a header announced it")

        testCase
            "over HTTP/2 the authority is the host, a cookie in parts is one line, and other lines stay apart"
            (fun () ->
                let given = Queue()
                let table = tableOf [ showing "/a" 0UL given ]

                use running =
                    startWith HttpProtocols.Http2 ignore (Adapter.mount (options ()) (hostOf (Handed())) table)

                Http2Wire.getOf "/a"
                @ [ "cookie", "a=1"; "x-b", "1"; "cookie", "b=2"; "x-b", "2" ]
                |> Http2Wire.send running.Port
                |> ignore

                let given = given.Dequeue()

                Expect.equal
                    (linesByName given.Headers)
                    [ "cookie", [ "a=1; b=2" ]; "host", [ "app.example" ]; "x-b", [ "1"; "2" ] ]
                    "the lines"

                Expect.isFalse given.UnannouncedBody "there is no body")

        testCase "over HTTP/2 a body that no header announces is told of, and is counted" (fun () ->
            let given = Queue()
            let handed = Handed()

            let table =
                tableOf [ counting "/none" 0UL; counting "/some" 10UL; showing "/shown" 10UL given ]

            use running =
                startWith HttpProtocols.Http2 ignore (Adapter.mount (options ()) (hostOf handed) table)

            use client = new HttpClient(Timeout = TimeSpan.FromMinutes 2.)

            let post (path: string) (body: string) =
                use message =
                    new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{running.Port}{path}")

                message.Version <- Net.HttpVersion.Version20
                message.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
                message.Headers.Host <- "app.example"
                message.Content <- new Unannounced(body)
                use came = client.SendAsync(message).GetAwaiter().GetResult()
                let text = came.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                int came.StatusCode, text, refusedFor (next "record" handed.Records)

            Expect.equal (post "/none" "a") (413, "", Some Reason.BodyNotTaken) "a row that takes none refuses it"
            Expect.equal (post "/some" "0123456789") (200, "10", None) "a body within the limit is read"
            Expect.equal (post "/some" "0123456789a") (413, "", Some Reason.BodyPastLimit) "and one past it is refused"
            post "/shown" "a" |> ignore
            let given = given.Dequeue()
            Expect.isTrue given.UnannouncedBody "the head says that a body follows"
            Expect.isEmpty (contentsOf "Content-Length" given.Headers) "that no line announces")

        testCase "a stage can read the connection from the framework's accessor" (fun () ->
            let accessor = HttpContextAccessor()
            let handed = Handed()
            let mutable address = null

            let host = {
                hostOf handed with
                    Stages = {
                        (hostOf handed).Stages with
                            Identify =
                                fun _ ->
                                    address <- accessor.HttpContext.Connection.RemoteIpAddress
                                    async.Return Identity.Anonymous
                    }
            }

            use running =
                startWith
                    HttpProtocols.Http1
                    (fun builder -> builder.Services.AddSingleton<IHttpContextAccessor> accessor |> ignore)
                    (Adapter.mount (options ()) host (tableOf [ counting "/a" 0UL ]))

            exchange running.Port (get "/a") |> ignore
            Expect.equal address Net.IPAddress.Loopback "the address of the client")

        testCase "a body past the row's limit is refused while it is read, with a length and without one" (fun () ->
            let handed = Handed()

            use running = mounted (options ()) (hostOf handed) (tableOf [ counting "/in" 10UL ])

            // Neither client sends the rest of its body, so an answer that waited for it would not come.
            for headers, body in
                [
                    [ "Content-Length", "1000000" ], "0123456789a"
                    [ "Transfer-Encoding", "chunked" ], "b\r\n0123456789a\r\n"
                ] do
                use connection = new Connection(running.Port)
                connection.Send(request "POST" "/in" headers + body)
                Expect.equal (statusOf (connection.Read())) (Some 413) "it is refused"
                let record = next "record" handed.Records
                Expect.equal (refusedFor record) (Some Reason.BodyPastLimit) "by the count of what came"
                Expect.equal record.Verdict (Some ServeVerdict.Serve) "after it was admitted")

        testCase "the server's own body limit refuses nothing that a row takes" (fun () ->
            use running =
                startWith
                    HttpProtocols.Http1
                    (fun builder ->
                        builder.WebHost.ConfigureKestrel(fun server ->
                            server.Limits.MaxRequestBodySize <- Nullable 10L)
                        |> ignore)
                    (Adapter.mount (options ()) (hostOf (Handed())) (tableOf [ counting "/in" 100UL ]))

            let body = String('a', 50)

            for headers, body in
                [
                    [ "Content-Length", "50" ], body
                    [ "Transfer-Encoding", "chunked" ], $"32\r\n{body}\r\n0\r\n\r\n"
                ] do
                let came = exchange running.Port (request "POST" "/in" headers + body)
                Expect.equal (came |> Option.map _.Body) (Some "50") "all of it is read")

        testCase "what is left of a body is never read as a request" (fun () ->
            let table =
                tableOf [
                    counting "/in" 10UL
                    answering "/smuggled" (Served.answerOf 200 "smuggled")
                    answering "/after" (Served.answerOf 200 "after")
                    {
                        Path = "/ignores"
                        BodyBytes = 1000000UL
                        Handler = fun _ _ -> async.Return(Served.answerOf 200 "ignored")
                    }
                ]

            use running = mounted (options ()) (hostOf (Handed())) table
            let hidden = String.replicate 100 (get "/smuggled")

            for target, status in [ "/in", 413; "/ignores", 200 ] do
                use connection = new Connection(running.Port)

                connection.Send(
                    request "POST" target [ "Content-Length", string hidden.Length ]
                    + hidden
                    + get "/after"
                )

                Expect.equal (statusOf (connection.Read())) (Some status) target

                Expect.equal
                    (connection.Read() |> Option.map _.Body)
                    (Some "after")
                    "the next response is the next request's")

        testCase "a connection whose refused body never ends is ended by the server" (fun () ->
            use running =
                mounted (options ()) (hostOf (Handed())) (tableOf [ counting "/in" 10UL ])

            use connection = new Connection(running.Port)
            connection.Send(request "POST" "/in" [ "Content-Length", "1000000" ] + "0123456789a")
            Expect.equal (statusOf (connection.Read())) (Some 413) "it is refused"
            Expect.isTrue (connection.HasEnded()) "and the server does not wait for the rest for ever")

        testCase "a read that waits when the row's time is over is given up, and the connection stays" (fun () ->
            let time = Served.ManualTime()
            let host = { hostOf (Handed()) with Time = time }
            use waits = new SemaphoreSlim(0)

            let reading: Route = {
                Path = "/reads"
                BodyBytes = 100UL
                Handler =
                    fun _ body -> async {
                        let! _ = body.Read()
                        let! next = Async.StartChild(body.Read())
                        waits.Release() |> ignore
                        let! _ = next
                        return Served.answerOf 200 "read"
                    }
            }

            use running =
                mounted (options ()) host (tableOf [ reading; counting "/after" 10UL ])

            use connection = new Connection(running.Port)
            connection.Send(request "POST" "/reads" [ "Content-Length", "5" ] + "ab")
            Expect.isTrue (waits.Wait 120000) "the handler waits for the rest"
            time.Advance(TimeSpan.FromSeconds 120.)
            Expect.equal (statusOf (connection.Read())) (Some 503) "it is refused with its body still on the way"
            connection.Send("cde" + request "POST" "/after" [ "Content-Length", "3" ] + "abc")
            Expect.equal (connection.Read() |> Option.map _.Body) (Some "3") "the next request has its own body, whole"
            Expect.isEmpty running.Errors "and the server found nothing wrong")

        testCase "a body that the server cannot read fails in the handler, and the request is a failure" (fun () ->
            let handed = Handed()

            use running = mounted (options ()) (hostOf handed) (tableOf [ counting "/in" 10UL ])

            use connection = new Connection(running.Port)
            connection.Send(request "POST" "/in" [ "Transfer-Encoding", "chunked" ] + "zz\r\n")
            Expect.equal (statusOf (connection.Read())) (Some 500) "it is no refusal for its size"
            Expect.equal (refusedFor (next "record" handed.Records)) (Some Reason.ServingFailed) "it failed"

            Expect.isTrue
                (next "failure" handed.Failures :? Microsoft.AspNetCore.Http.BadHttpRequestException)
                "with what the server said"

            Expect.isTrue (connection.HasEnded()) "and the connection is ended")

        testCase "a client that goes away is answered nothing, and is no failure" (fun () ->
            let handed = Handed()
            use reached = new SemaphoreSlim(0)

            let table =
                tableOf [
                    {
                        Path = "/reads"
                        BodyBytes = 100UL
                        Handler =
                            fun _ body -> async {
                                let! _ = body.Read()
                                reached.Release() |> ignore
                                let! count = countBody body
                                return Served.answerOf 200 (string count)
                            }
                    }
                    {
                        Path = "/waits"
                        BodyBytes = 100UL
                        Handler =
                            fun _ _ -> async {
                                reached.Release() |> ignore
                                return! Served.never
                            }
                    }
                ]

            let running = mounted (options ()) (hostOf handed) table

            for target in [ "/reads"; "/waits" ] do
                for leave in
                    [
                        // It says that it sends no more, which the server takes for leaving.
                        fun (connection: Connection) ->
                            connection.Socket.Shutdown Net.Sockets.SocketShutdown.Send
                            Expect.isTrue (connection.HasEnded()) "nothing is written"
                        // It is gone at once.
                        fun connection ->
                            connection.Socket.LingerState <- Net.Sockets.LingerOption(true, 0)
                            connection.Socket.Close()
                    ] do
                    use connection = new Connection(running.Port)
                    connection.Send(request "POST" target [ "Content-Length", "50" ] + "abc")
                    Expect.isTrue (reached.Wait 120000) "the handler runs"
                    leave connection
                    Expect.equal (next "record" handed.Records).Outcome ServeOutcome.Cancelled target

            (running :> IDisposable).Dispose()
            Expect.equal handed.Failures.Count 0 "the application is told of no failure"
            Expect.isEmpty running.Errors "and none is logged")

        testCase "every serving of the corpus is answered over a socket as the corpus says, or is named" (fun () ->
            let mutable otherwise = []

            for vector in Corpus.servings.Value do
                let surface =
                    Surface.validate RawRows.Allowed vector.Surface
                    |> Result.defaultWith (failtestf "%s: %A" vector.Name)

                let case = vector.Case surface

                match saidOtherwise.TryFind vector.Name with
                | None ->
                    Expect.equal
                        (Served.serve (OverSocket.library onKestrel) case |> comparable)
                        (comparable vector.Expected)
                        vector.Name
                | Some(status, body) ->
                    otherwise <- vector.Name :: otherwise

                    if status.IsSome then
                        let found = Served.serve (OverSocket.library onKestrel) case
                        Expect.equal (Some found.Status, found.Body) (status, body) vector.Name

            Expect.equal (set otherwise) (saidOtherwise.Keys |> set) "every name is one of the corpus")
    ]
