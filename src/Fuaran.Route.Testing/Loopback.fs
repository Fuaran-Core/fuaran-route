// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.Testing

open System.Text
open Fuaran.Route
open Fuaran.Transport

/// What a test chooses of how its requests are sent.
type LoopbackOptions = {
    /// The host that a request is for where neither its address nor a `Host` line of its own names one, as the base
    /// address of a client does. With none, such a request has no `Host` line.
    Host: string option
    /// The last change to a request before the table is given it: `id`, or what a client's request cannot say, such as a
    /// body in pieces, a body that no header announces, a target that is itself an address or has a `#` in it, or a content
    /// with spaces at its ends.
    AsSent: ServerRequest -> ServerRequest
}

/// A served table as a transport, in process and with no socket. For tests.
[<RequireQualifiedAccess>]
module Loopback =

    /// Requests for this host, sent as a client sends them.
    let toHost (name: string) : LoopbackOptions = { Host = Some name; AsSent = id }

    /// The request with no line that announces its body, as HTTP/2 allows: for `LoopbackOptions.AsSent`.
    let unannounced (request: ServerRequest) : ServerRequest =
        let announces (header: HeaderField) =
            Headers.sameName "Content-Length" header.Field
            || Headers.sameName "Transfer-Encoding" header.Field

        {
            request with
                Head = {
                    request.Head with
                        Headers = request.Head.Headers |> List.filter (announces >> not)
                        UnannouncedBody = true
                }
        }

    /// Read a body to its end, and leave it if what is done with a piece raises.
    let private readTo (take: byte[] -> unit) (stream: HttpByteStream) : Async<unit> =
        let rec next () = async {
            match! stream.Next() with
            | Some piece ->
                take piece
                return! next ()
            | None -> return ()
        }

        async {
            try
                do! next ()
            finally
                stream.Abandon()
        }

    let private readWhole (stream: HttpByteStream) : Async<HttpByteResponse> = async {
        let pieces = ResizeArray()
        do! readTo pieces.Add stream

        return {
            HttpByteResponse.StatusCode = stream.StatusCode
            Headers = stream.Headers
            Body = Array.concat pieces
        }
    }

    /// Hand on the text of a body as its pieces come. A character that two pieces share is handed on whole, with the second,
    /// and a byte order mark at the start is left out, as `HttpByteResponse.toText` leaves it out.
    let private readText (onChunk: string -> unit) (stream: HttpByteStream) : Async<unit> =
        let decoder = Encoding.UTF8.GetDecoder()
        let mutable isStart = true

        let decode (bytes: byte[]) (isEnd: bool) =
            let chars = Array.zeroCreate<char> (Encoding.UTF8.GetMaxCharCount bytes.Length)
            let count = decoder.GetChars(bytes, 0, bytes.Length, chars, 0, isEnd)

            if count > 0 then
                let from = if isStart && chars.[0] = '\uFEFF' then 1 else 0
                isStart <- false

                if count > from then
                    onChunk (System.String(chars, from, count - from))

        async {
            do! readTo (fun piece -> decode piece false) stream
            decode [||] true
        }

    /// A transport that serves each request with `Serve.request`, and hands what that answers to the client. It decides
    /// nothing. A client that cancels a call, or abandons a stream, is a client that left.
    let transport
        (options: LoopbackOptions)
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        : IHttpTransport =
        let call (request: HttpByteRequest) (read: HttpByteStream -> Async<'answer>) : Async<'answer> = async {
            let! cancellation = Async.CancellationToken
            let sent = Incoming.request options.Host request |> options.AsSent
            let! response = Serve.request host served sent
            let stream = Outgoing.begin' host sent.Head.Method response
            use _ = cancellation.Register(fun () -> stream.Abandon())
            return! read stream
        }

        { new IHttpTransport with
            member _.Send request = async {
                let! response = call (HttpByteRequest.ofText request) readWhole
                return HttpByteResponse.toText response
            }

            member _.Stream(request, onChunk) =
                call (HttpByteRequest.ofText request) (fun stream -> async {
                    let answer: HttpResponse = {
                        StatusCode = stream.StatusCode
                        Headers = stream.Headers
                        Body = ""
                    }

                    if HttpResponse.isSuccess answer then
                        do! readText onChunk stream
                        return answer
                    else
                        let! response = readWhole stream
                        return HttpByteResponse.toText response
                })

            member _.SendBytes request = call request readWhole
            member _.StreamBytes request = call request async.Return
        }
