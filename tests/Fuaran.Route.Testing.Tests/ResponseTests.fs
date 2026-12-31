// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Loopback.Response`: what a client is answered by each member of the transport.
module Fuaran.Route.Testing.Tests.ResponseTests

open System
open System.Threading
open Expecto
open Fuaran.Route
open Fuaran.Route.Testing
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Testing.Tests.InProcess
open Fuaran.Transport

let private transportTo (response: Response) : IHttpTransport =
    transportOver (Handed()) [ answering "/a" response ]

/// What each member hands to a client of the body of a response, joined.
let private bodies (response: Response) : (string * byte[]) list =
    let transport = transportTo response
    let request = HttpRequest.get "/a" []

    [
        "Send", utf8 (transport.Send request |> Served.within).Body
        "Stream",
        (let text = Text.StringBuilder()
         let whole = transport.Stream(request, text.Append >> ignore) |> Served.within
         utf8 (text.ToString() + whole.Body))
        "SendBytes", (transport.SendBytes(HttpByteRequest.ofText request) |> Served.within).Body
        "StreamBytes",
        async {
            let! stream = transport.StreamBytes(HttpByteRequest.ofText request)
            return! rest stream
        }
        |> Served.within
        |> Array.concat
    ]

/// Every way to cut bytes in two.
let private cuts (bytes: byte[]) : byte[] list list = [
    for at in 0 .. bytes.Length -> [ bytes.[.. at - 1]; bytes.[at..] ]
]

let private chunksOf (all: byte[] list) : string list =
    let chunks = ResizeArray()

    (transportTo (pushing 200 (pieces all))).Stream(HttpRequest.get "/a" [], chunks.Add)
    |> Served.within
    |> ignore

    List.ofSeq chunks

let tests =
    testList "Loopback.Response" [
        testCase "each member gives a whole body and a pushed one whole, whatever pieces are empty" (fun () ->
            for name, body in bodies (Served.answerOf 200 "whole") do
                Expect.equal (Served.textOf (ReadOnlyMemory body)) "whole" $"{name}, a body that is all there"

            for name, body in bodies (Served.answerOf 200 "") do
                Expect.isEmpty body $"{name}, no body"

            for all in
                [
                    [ ""; "a"; "b" ]
                    [ "a"; ""; "b" ]
                    [ "a"; "b"; "" ]
                    [ ""; ""; "a"; ""; ""; "b"; ""; "" ]
                ] do
                for name, body in bodies (pushing 200 (pieces (List.map utf8 all))) do
                    Expect.equal (Served.textOf (ReadOnlyMemory body)) "ab" $"%s{name}, %A{all}"

            for name, body in bodies (pushing 200 (pieces [ [||]; [||] ])) do
                Expect.isEmpty body $"{name}, nothing but empty pieces")

        testCase "text arrives as it was sent wherever its bytes are cut, and as it is read whole" (fun () ->
            let text = "a\u00e9\u20ac\U0001F600z"

            for all in cuts (utf8 text) do
                let chunks = chunksOf all
                Expect.equal (String.concat "" chunks) text $"%A{all}"
                Expect.isFalse (List.contains "" chunks) "no chunk is empty"

            Expect.equal
                (utf8 text
                 |> Array.map Array.singleton
                 |> List.ofArray
                 |> chunksOf
                 |> String.concat "")
                text
                "a byte at a time"

            // A mark at the start is left out, and bytes that are not text are read as U+FFFD, in both members.
            for bytes in
                [
                    [| 0xEFuy; 0xBBuy; 0xBFuy; 97uy |]
                    [| 97uy; 0xEFuy; 0xBBuy; 0xBFuy |]
                    [| 0xEFuy; 0xBBuy; 0xBFuy; 0xEFuy; 0xBBuy; 0xBFuy |]
                    [| 97uy; 0xE2uy; 0x82uy |]
                    [| 0xFFuy; 97uy |]
                ] do
                let whole =
                    (transportTo (pushing 200 (pieces [ bytes ]))).Send(HttpRequest.get "/a" [])
                    |> Served.within

                for all in cuts bytes do
                    Expect.equal (chunksOf all |> String.concat "") whole.Body $"%A{all}")

        testCase "a response that is not a success is not given to the callback, and is in the answer" (fun () ->
            for body in
                [
                    ResponseBody.Whole(Served.bytesOf "why")
                    ResponseBody.Pushed(pieces [ utf8 "wh"; utf8 "y" ])
                ] do
                for status, isSuccess in [ 200, true; 299, true; 300, false; 404, false; 500, false ] do
                    let transport =
                        transportTo {
                            Status = status
                            Headers = []
                            Body = body
                        }

                    let chunks = ResizeArray()

                    let answer = transport.Stream(HttpRequest.get "/a" [], chunks.Add) |> Served.within

                    Expect.equal
                        (answer.StatusCode, answer.Body, String.concat "" chunks)
                        (if isSuccess then status, "", "why" else status, "why", "")
                        $"Stream, {status}"

                    let stream = transport.StreamBytes(getBytes "/a") |> Served.within
                    Expect.equal stream.StatusCode status "StreamBytes answers the status"

                    Expect.equal
                        (rest stream |> Served.within |> Array.concat)
                        (utf8 "why")
                        "and the body is read from the stream")

        testCase "a pushed body that raises is cut off in every member, and the application is told" (fun () ->
            let failing: (string * Async<unit>) list = [
                "it raises", async { failwith "the store went away" }
                "it cancels itself", async { return raise (OperationCanceledException()) }
                "it is cancelled",
                Async.FromContinuations(fun (_, _, cancelled) -> cancelled (OperationCanceledException()))
            ]

            for how, fail in failing do
                let handed = Handed()

                let push send = async {
                    do! pieces [ utf8 "one"; utf8 "two" ] send
                    return! fail
                }

                let transport = transportOver handed [ answering "/a" (pushing 200 push) ]
                let request = HttpRequest.get "/a" []

                let isCutOff (member': string) (work: Async<'value>) =
                    let why = raised $"{how}, {member'}" work
                    Expect.isTrue (why :? IO.IOException) $"{how}, {member'}: {why}"
                    Expect.isFalse (string why |> _.Contains("store")) "a client is not told why"
                    next "failure" handed.Failures |> ignore

                isCutOff "Send" (transport.Send request)
                isCutOff "SendBytes" (transport.SendBytes(HttpByteRequest.ofText request))
                let chunks = ResizeArray()
                isCutOff "Stream" (transport.Stream(request, chunks.Add))
                Expect.equal (String.concat "" chunks) "onetwo" "what came before was handed on"

                let stream = transport.StreamBytes(HttpByteRequest.ofText request) |> Served.within

                let first = stream.Next() |> Served.within
                let second = stream.Next() |> Served.within
                Expect.equal [ first; second ] [ Some(utf8 "one"); Some(utf8 "two") ] "what came before is read"
                isCutOff "StreamBytes" (stream.Next())
                Expect.isTrue (raised "again" (stream.Next()) :? IO.IOException) "and it does not turn into an end")

        testCase "bytes are the client's to keep, and the handler's to use again" (fun () ->
            let reused = utf8 "one"

            let push (send: ReadOnlyMemory<byte> -> Async<bool>) = async {
                let! _ = send (ReadOnlyMemory reused)
                utf8 "two" |> fun next -> next.CopyTo(reused, 0)
                let! _ = send (ReadOnlyMemory reused)
                utf8 "xxx" |> fun next -> next.CopyTo(reused, 0)
            }

            let whole = utf8 "whole"

            let transport =
                transportOver (Handed()) [
                    answering "/pushed" (pushing 200 push)
                    answering "/whole" {
                        Served.answerOf 200 "" with
                            Body = ResponseBody.Whole(ReadOnlyMemory whole)
                    }
                ]

            let stream = transport.StreamBytes(getBytes "/pushed") |> Served.within
            Expect.equal (rest stream |> Served.within) [ utf8 "one"; utf8 "two" ] "each piece as it was pushed"
            let answer = transport.SendBytes(getBytes "/whole") |> Served.within
            answer.Body.[0] <- 0uy
            Expect.sequenceEqual whole (utf8 "whole") "a client that writes in what it was given changes nothing here")

        testCase "a client that cancels a call has left, in every member" (fun () ->
            for name, call in members do
                let handed = Handed()
                let isRunning = Signal()

                let transport =
                    transportOver handed [
                        route "/a" (fun _ _ -> async {
                            isRunning.Set()
                            return! Served.never
                        })
                    ]

                use cancellation = new CancellationTokenSource()

                let calling =
                    Async.StartAsTask(call transport "/a", cancellationToken = cancellation.Token)

                Served.within (isRunning.Wait())
                cancellation.Cancel()
                isCancelled name calling

                let record = next "record" handed.Records
                Expect.equal record.Outcome ServeOutcome.Cancelled $"{name}: it is noted as cancelled"
                Expect.equal handed.Failures.Count 0 $"{name}: and is no failure")
    ]
