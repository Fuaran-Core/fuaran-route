// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Adapter.Response`: what the adapter writes of what a request was answered, read from the socket.
module Fuaran.Route.AspNetCore.Tests.ResponseTests

open System
open System.IO.Compression
open System.Net.Http
open System.Text
open Expecto
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.AspNetCore.Tests.Wire
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection

let private withHeaders (headers: (string * string) list) (response: Response) : Response = {
    response with
        Headers = headers |> List.map (fun (name, content) -> { Field = name; Content = content })
}

let private pushing (status: int) (pieces: string list) (pushed: ResizeArray<bool>) : Response = {
    Status = status
    Headers = []
    Body =
        ResponseBody.Pushed(fun send -> async {
            for piece in pieces do
                let! isThere = send (Served.bytesOf piece)
                pushed.Add isThere
        })
}

/// Send a request to an application, and read its whole answer.
let private ask (running: Application) (method: string) (target: string) (headers: (string * string) list) : Came =
    use connection = new Connection(running.Port)
    connection.Send(request method target headers)

    connection.ReadTo method
    |> Option.defaultWith (fun () -> failtestf "%s was not answered" target)

/// Send a request over HTTP/2, and read its whole answer as it was received.
let private askOverHttp2 (running: Application) (method: string) (target: string) : Came =
    use client = new HttpClient(Timeout = TimeSpan.FromMinutes 2.)

    use message =
        new HttpRequestMessage(HttpMethod method, $"http://127.0.0.1:{running.Port}{target}")

    message.Version <- Net.HttpVersion.Version20
    message.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    message.Headers.Host <- "app.example"
    use came = client.SendAsync(message).GetAwaiter().GetResult()

    {
        Status = int came.StatusCode
        Headers = [
            for lines in [ came.Headers.NonValidated; came.Content.Headers.NonValidated ] do
                for KeyValue(name, contents) in lines do
                    for content in contents do
                        { Field = name; Content = content }
        ]
        Body = came.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        IsWhole = true
    }

/// Each protocol, and what asks over it.
let private protocols = [
    HttpProtocols.Http1, (fun running method target -> ask running method target [])
    HttpProtocols.Http2, askOverHttp2
]

/// The lines of a response that say how it is framed.
let private framing (came: Came) =
    contentsOf "Content-Length" came.Headers, contentsOf "Transfer-Encoding" came.Headers

let tests =
    testList "Adapter.Response" [
        testCase "a whole response is written with its length, and its header lines as they were given" (fun () ->
            let response =
                Served.answerOf 201 "made"
                |> withHeaders [ "Set-Cookie", "a=1"; "X-One", "1"; "Set-Cookie", "b=2"; "x-one", "2" ]

            use running =
                mounted (options ()) (hostOf (Handed())) (tableOf [ answering "/a" response ])

            let came = ask running "GET" "/a" []
            Expect.equal (came.Status, came.Body, came.IsWhole) (201, "made", true) "the response"
            Expect.equal (framing came) ([ "4" ], []) "its length is said"
            Expect.equal (contentsOf "Set-Cookie" came.Headers) [ "a=1"; "b=2" ] "each line is one line"
            Expect.equal (contentsOf "X-One" came.Headers) [ "1"; "2" ] "a name in two spellings is one name")

        testCase "a pushed response is written in pieces, with no length" (fun () ->
            let pushed = ResizeArray()

            use running =
                mounted
                    (options ())
                    (hostOf (Handed()))
                    (tableOf [ answering "/a" (pushing 200 [ "one"; ""; "two" ] pushed) ])

            let came = ask running "GET" "/a" []
            Expect.equal (came.Body, came.IsWhole) ("onetwo", true) "every piece, and the end"
            Expect.equal (framing came) ([], [ "chunked" ]) "no length is said"
            Expect.sequenceEqual pushed [ true; true; true ] "each was flushed to a client that is there")

        testCase "how a response is framed is not the handler's to say" (fun () ->
            let lines = [
                "Content-Length", "1"
                "transfer-encoding", "gzip"
                "Connection", "close"
                "X-Kept", "1"
            ]

            let pushed = ResizeArray()

            let table =
                tableOf [
                    answering "/whole" (Served.answerOf 200 "whole" |> withHeaders lines)
                    answering "/pushed" (pushing 200 [ "pushed" ] pushed |> withHeaders lines)
                ]

            use running = mounted (options ()) (hostOf (Handed())) table
            use connection = new Connection(running.Port)

            // The two are asked for on one connection, which the handler's line does not close.
            for target, framed in [ "/whole", ([ "5" ], []); "/pushed", ([], [ "chunked" ]) ] do
                connection.Send(get target)
                let came = connection.Read().Value
                Expect.equal ("/" + came.Body) target "the body is not cut or read as something else"
                Expect.equal (framing came) framed "the server says how it is framed"
                Expect.isEmpty (contentsOf "Connection" came.Headers) "and what becomes of the connection"
                Expect.equal (contentsOf "X-Kept" came.Headers) [ "1" ] "other lines stay")

        testCase "a response to HEAD has no body, and one that is pushed is not run" (fun () ->
            let pushed = ResizeArray()
            let memory = StreamMemory 16

            let table =
                tableOf [
                    answering "/whole" (Served.answerOf 200 "whole")
                    answering "/none" (Served.answerOf 200 "")
                    answering "/pushed" (pushing 200 [ "pushed" ] pushed)
                ]

            use running = mounted (optionsWith memory.Register) (hostOf (Handed())) table
            use connection = new Connection(running.Port)

            for target, length in [ "/whole", [ "5" ]; "/none", []; "/pushed", []; "/missing", [] ] do
                connection.Send(request "HEAD" target [])
                // A body here would be read as the head of the next response.
                let came = (connection.ReadTo "HEAD").Value
                Expect.equal came.Status (if target = "/missing" then 404 else 200) target

                Expect.equal
                    (contentsOf "Content-Length" came.Headers)
                    length
                    "the length, where the handler gave a body"

            Expect.isEmpty pushed "the function is not called")

        testCase "a status that has no body is written without the one its handler gave" (fun () ->
            let pushed = ResizeArray()
            let statuses = [ 204; 205; 304 ]

            let table =
                tableOf [
                    for status in statuses do
                        answering $"/whole/{status}" (Served.answerOf status "body")
                        answering $"/pushed/{status}" (pushing status [ "body" ] pushed)
                    answering "/after" (Served.answerOf 200 "after")
                ]

            use running = mounted (options ()) (hostOf (Handed())) table
            use connection = new Connection(running.Port)

            for status in statuses do
                for target in [ $"/whole/{status}"; $"/pushed/{status}" ] do
                    connection.Send(get target)
                    let came = connection.Read().Value
                    Expect.equal (came.Status, came.Body) (status, "") target

            connection.Send(get "/after")

            Expect.equal
                (connection.Read() |> Option.map _.Body)
                (Some "after")
                "no byte of one is left on the connection"

            Expect.isEmpty pushed "and none is run")

        testCase "a response to HEAD is answered whatever its status and its body" (fun () ->
            let pushed = ResizeArray()

            // The length of each: that of the bytes the handler gave, where the status may have any. A 205 says that
            // it has none, under `GET` too.
            let answers = [
                "/200", 200, Served.answerOf 200 "whole", [ "5" ]
                "/404", 404, Served.answerOf 404 "whole", [ "5" ]
                "/204", 204, Served.answerOf 204 "whole", []
                "/205", 205, Served.answerOf 205 "whole", [ "0" ]
                "/304", 304, Served.answerOf 304 "whole", [ "5" ]
                "/204-none", 204, Served.answerOf 204 "", []
                "/205-none", 205, Served.answerOf 205 "", [ "0" ]
                "/304-none", 304, Served.answerOf 304 "", []
                "/204-pushed", 204, pushing 204 [ "one" ] pushed, []
                "/205-pushed", 205, pushing 205 [ "one" ] pushed, [ "0" ]
                "/304-pushed", 304, pushing 304 [ "one" ] pushed, []
            ]

            let table =
                tableOf [
                    for path, _, response, _ in answers -> answering path (response |> withHeaders [ "X-Kept", "1" ])
                ]

            for protocol, ask in protocols do
                let handed = Handed()

                use running =
                    startWith protocol ignore (Adapter.mount (options ()) (hostOf handed) table)

                for path, status, _, length in answers do
                    let came: Came = ask running "HEAD" path
                    Expect.equal (came.Status, came.Body) (status, "") $"{protocol} {path}"
                    Expect.equal (framing came) (length, []) $"{protocol} {path}: its length"
                    Expect.equal (contentsOf "X-Kept" came.Headers) [ "1" ] $"{protocol} {path}: its line"

                Expect.equal (contentsOf "Content-Length" (ask running "GET" "/205").Headers) [ "0" ] "as under GET"
                Expect.equal handed.Failures.Count 0 $"{protocol}: nothing failed"

            Expect.isEmpty pushed "and no function is run")

        testCase "a length that something in front had set is not kept" (fun () ->
            let table =
                tableOf [
                    answering "/pushed" (pushing 200 [ "one"; "two" ] (ResizeArray()))
                    answering "/204" (Served.answerOf 204 "")
                    answering "/whole" (Served.answerOf 200 "whole")
                ]

            for protocol, ask in protocols do
                let handed = Handed()

                use running =
                    startWith protocol ignore (fun app ->
                        app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
                            context.Response.ContentLength <- 3L
                            rest.Invoke context)
                        |> ignore

                        Adapter.mount (options ()) (hostOf handed) table app)

                for method, path, status, body, length in
                    [
                        "GET", "/pushed", 200, "onetwo", []
                        "HEAD", "/pushed", 200, "", []
                        "GET", "/204", 204, "", []
                        "HEAD", "/204", 204, "", []
                        "GET", "/whole", 200, "whole", [ "5" ]
                        "HEAD", "/whole", 200, "", [ "5" ]
                    ] do
                    let came: Came = ask running method path

                    Expect.equal
                        (came.Status, came.Body, came.IsWhole)
                        (status, body, true)
                        $"{protocol} {method} {path}"

                    Expect.equal
                        (contentsOf "Content-Length" came.Headers)
                        length
                        $"{protocol} {method} {path}: its length"

                Expect.equal handed.Failures.Count 0 $"{protocol}: nothing failed")

        testCase "a header line with no content is written, wherever it stands among those of its name" (fun () ->
            let contents = [
                "X-Alone", [ "" ]
                "X-First", [ ""; "a" ]
                "X-Between", [ "a"; ""; "b" ]
                "X-Last", [ "a"; "" ]
                "X-Twice", [ ""; "" ]
                "ETag", [ "" ]
            ]

            let response =
                Served.answerOf 200 "whole"
                |> withHeaders [
                    for name, contents in contents do
                        for content in contents -> name, content
                ]

            for protocol, ask in protocols do
                use running =
                    startWith
                        protocol
                        ignore
                        (Adapter.mount (options ()) (hostOf (Handed())) (tableOf [ answering "/a" response ]))

                let came: Came = ask running "GET" "/a"
                Expect.equal (came.Status, came.Body) (200, "whole") $"{protocol}"

                for name, contents in contents do
                    Expect.equal (contentsOf name came.Headers) contents $"{protocol} {name}: each line, in order")

        testCase
            "a header line the server refuses makes the request a failure, and what stood in front stays"
            (fun () ->
                let handed = Handed()

                let response =
                    Served.answerOf 200 "body"
                    |> withHeaders [
                        "X-Front", "handler"
                        "X-Front", ""
                        "X-Front-Empty", "handler"
                        "X-Good", "1"
                        "X-Empty", ""
                        "X-Bad", "caf\u00e9"
                    ]

                use running =
                    startWith HttpProtocols.Http1 ignore (fun app ->
                        app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
                            context.Response.Headers["X-Front"] <- "front"
                            context.Response.Headers["X-Front-Empty"] <- ""
                            rest.Invoke context)
                        |> ignore

                        Adapter.mount (options ()) (hostOf handed) (tableOf [ answering "/a" response ]) app)

                let came = ask running "GET" "/a" []
                Expect.equal (came.Status, came.Body, framing came) (500, "", ([ "0" ], [])) "the library's failure"
                Expect.equal (contentsOf "X-Front" came.Headers) [ "front" ] "the line that was there before"
                Expect.equal (contentsOf "X-Front-Empty" came.Headers) [ "" ] "and the one with no content"

                for name in [ "X-Good"; "X-Empty"; "X-Bad" ] do
                    Expect.isEmpty (contentsOf name came.Headers) $"{name}: none of the handler's"

                Expect.isTrue
                    (next "failure" handed.Failures :? InvalidOperationException)
                    "the application is told why")

        testCase "nothing after the mount runs, and a request no row answers is given the library's refusal" (fun () ->
            let handed = Handed()
            let mutable isPassed = false

            use running =
                startWith HttpProtocols.Http1 ignore (fun app ->
                    app.MapGet("/endpoint", Func<string>(fun () -> "endpoint")) |> ignore

                    Adapter.mount
                        (options ())
                        (hostOf handed)
                        (tableOf [ answering "/a" (Served.answerOf 200 "a") ])
                        app

                    app.Run(fun context ->
                        isPassed <- true
                        context.Response.WriteAsync "after"))

            for target in [ "/endpoint"; "/missing" ] do
                let came = ask running "GET" target []
                Expect.equal (came.Status, came.Body, framing came) (404, "", ([ "0" ], [])) target

                match (next "record" handed.Records).Outcome with
                | ServeOutcome.Refused refused -> Expect.equal refused.Reason Reason.NoRow "no row of the table"
                | outcome -> failtestf "%A" outcome

            Expect.isFalse isPassed "what is added after it is not reached"
            let came = ask running "DELETE" "/a" []
            Expect.equal came.Status 405 "a method that is not answered"
            Expect.equal (contentsOf "Allow" came.Headers) [ "GET, HEAD, POST" ] "and the ones that are")

        testCase "a response can be compressed by what stands in front, and a pushed piece still arrives" (fun () ->
            use pieceRead = new Threading.SemaphoreSlim(0)

            let pushed: Response =
                {
                    Status = 200
                    Headers = []
                    Body =
                        ResponseBody.Pushed(fun send -> async {
                            let! _ = send (Served.bytesOf "one")
                            // The second piece is sent only once the client has read the first.
                            do! pieceRead.WaitAsync() |> Async.AwaitTask
                            let! _ = send (Served.bytesOf "two")
                            return ()
                        })
                }
                |> withHeaders [ "Content-Type", "text/plain" ]

            use running =
                startWith
                    HttpProtocols.Http1
                    (fun builder -> builder.Services.AddResponseCompression() |> ignore)
                    (fun app ->
                        app.UseResponseCompression() |> ignore
                        Adapter.mount (options ()) (hostOf (Handed())) (tableOf [ answering "/a" pushed ]) app)

            use connection = new Connection(running.Port)
            connection.Send(request "GET" "/a" [ "Accept-Encoding", "gzip" ])
            let _, headers = connection.ReadHead().Value
            Expect.equal (contentsOf "Content-Encoding" headers) [ "gzip" ] "it is compressed"
            use whole = new IO.MemoryStream()

            let read () =
                match connection.ReadChunk() with
                | Some piece ->
                    whole.Write(Encoding.Latin1.GetBytes piece)
                    piece <> ""
                | None -> failtest "the body was cut off"

            let text () =
                use unzipped =
                    new GZipStream(new IO.MemoryStream(whole.ToArray()), CompressionMode.Decompress)

                let bytes = Array.zeroCreate<byte> 100
                Encoding.UTF8.GetString(bytes, 0, unzipped.ReadAtLeast(bytes.AsSpan(), 3, false))

            while text () <> "one" do
                read () |> ignore

            pieceRead.Release() |> ignore

            while read () do
                ()

            use unzipped =
                new IO.StreamReader(new GZipStream(new IO.MemoryStream(whole.ToArray()), CompressionMode.Decompress))

            Expect.equal (unzipped.ReadToEnd()) "onetwo" "both pieces, and the end")
    ]
