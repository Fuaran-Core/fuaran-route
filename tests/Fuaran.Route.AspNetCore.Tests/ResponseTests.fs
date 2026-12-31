// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Adapter.Response`: what the adapter writes of what a request was answered, read from the socket.
module Fuaran.Route.AspNetCore.Tests.ResponseTests

open System
open System.IO.Compression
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

        testCase
            "a header line the server refuses makes the request a failure, and what stood in front stays"
            (fun () ->
                let handed = Handed()

                let response =
                    Served.answerOf 200 "body"
                    |> withHeaders [ "X-Front", "handler"; "X-Good", "1"; "X-Bad", "caf\u00e9" ]

                use running =
                    startWith HttpProtocols.Http1 ignore (fun app ->
                        app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
                            context.Response.Headers["X-Front"] <- "front"
                            rest.Invoke context)
                        |> ignore

                        Adapter.mount (options ()) (hostOf handed) (tableOf [ answering "/a" response ]) app)

                let came = ask running "GET" "/a" []
                Expect.equal (came.Status, came.Body, framing came) (500, "", ([ "0" ], [])) "the library's failure"
                Expect.equal (contentsOf "X-Front" came.Headers) [ "front" ] "the line that was there before"
                Expect.isEmpty (contentsOf "X-Good" came.Headers) "and none of the handler's"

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
