// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.Testing

open System
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Fuaran.Route
open Fuaran.Transport

/// A header line, as both ends of a connection read one.
module internal Line =

    /// A content without the spaces and tabs at its ends, which HTTP/1.1 takes for no part of it. None stays none:
    /// what becomes of a line that has no content is for the table to say.
    let bare (content: string) : string =
        match content with
        | null -> null
        | _ -> content.Trim([| ' '; '\t' |])

/// The request a client sends, as a server hands it over.
module internal Incoming =

    let private sizeOfPiece = 16384

    /// The host an absolute address names, and its target: what follows the authority, as it is written. An address that
    /// is not absolute is a target, and names no host. The first `#` of any address and all that follows it are left out,
    /// since a client keeps a fragment to itself; an escaped one, `%23`, is a part of the target. **Nothing here reads an
    /// address as a `Uri` does**: that removes dot segments and decodes, and the decision would be asked about another
    /// target than the one that was written.
    let private split (address: string) : string option * string =
        let address =
            match address with
            | null -> null
            | _ ->
                match address.IndexOf '#' with
                | -1 -> address
                | at -> address.Substring(0, at)

        [ "http://", ":80"; "https://", ":443" ]
        |> List.tryFind (fun (scheme, _) ->
            not (isNull address)
            && address.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        |> function
            | None -> None, address
            | Some(scheme, usualPort) ->
                let rest = address.Substring scheme.Length

                let authority, target =
                    match rest.IndexOfAny [| '/'; '?' |] with
                    | -1 -> rest, ""
                    | at -> rest.Substring(0, at), rest.Substring at

                // A client sends no user and no usual port in a `Host` line, and `/` where the address has no path.
                let host = authority.Substring(authority.LastIndexOf '@' + 1)

                Some(
                    if host.EndsWith(usualPort, StringComparison.Ordinal) then
                        host.Substring(0, host.Length - usualPort.Length)
                    else
                        host
                ),
                if target.StartsWith '/' then target else "/" + target

    /// Whether a `Content-Length` line says this length.
    let private says (length: int) (content: string) =
        match UInt64.TryParse(content, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, said -> said = uint64 length
        | _ -> false

    /// A body in pieces. Each is in the same bytes as the one before it, as a server's are, so that a handler that keeps
    /// a piece without copying it is found out.
    let private piecesOf (body: byte[]) : unit -> Async<ReadOnlyMemory<byte> option> =
        let piece = Array.zeroCreate<byte> (min body.Length sizeOfPiece)
        let mutable at = 0

        fun () -> async {
            let length = min piece.Length (body.Length - at)

            if length = 0 then
                return None
            else
                Array.blit body at piece 0 length
                at <- at + length
                return Some(ReadOnlyMemory(piece, 0, length))
        }

    /// The request, with the lines a client adds: a `Host` line before the others where there is none, and a
    /// `Content-Length` line after them where there is a body that no line announces. No content has the spaces and tabs at
    /// its ends that a server takes off. It raises where a `Content-Length` line says another length than the body has,
    /// since no client could send that.
    let request (host: string option) (request: HttpByteRequest) : ServerRequest =
        let named, target = split request.Url
        let body = defaultArg request.Body [||]

        let lines = [ for name, content in request.Headers -> name, Line.bare content ]

        let contents name =
            lines |> List.filter (fst >> Headers.sameName name) |> List.map snd

        let lengths = contents "Content-Length"

        if not (List.forall (says body.Length) lengths) then
            invalidArg
                (nameof request)
                $"a Content-Length line says another length than the {body.Length} byte(s) of the body: use LoopbackOptions.AsSent to send that"

        {
            Head = {
                Method = request.Method
                Target = target
                Headers = [
                    if (contents "Host").IsEmpty then
                        for host in named |> Option.orElse host |> Option.toList do
                            { Field = "Host"; Content = host }

                    for name, content in lines do
                        { Field = name; Content = content }

                    if request.Body.IsSome && lengths.IsEmpty && (contents "Transfer-Encoding").IsEmpty then
                        {
                            Field = "Content-Length"
                            Content = string body.Length
                        }
                ]
                UnannouncedBody = false
            }
            ReadPiece = piecesOf body
        }

/// The response, as it reaches the client.
module internal Outgoing =

    /// The lines that say how a message is framed or what becomes of its connection, which a server writes itself.
    let private isServers (header: HeaderField) =
        [ "Content-Length"; "Transfer-Encoding"; "Connection" ]
        |> List.exists (fun name -> Headers.sameName name header.Field)

    /// Whether a server writes a header line with this content.
    let private isWritten (header: HeaderField) =
        header.Content |> String.forall (fun c -> c = '\t' || (c >= ' ' && c <= '~'))

    /// Give the application something that failed. It is not waited for, and what it raises is dropped.
    let private tell (host: ServeHost<'principal, 'scope, 'requirement>) (why: exn) : unit =
        Async.Start(
            async {
                try
                    do! host.Failed why
                with _ ->
                    ()
            },
            CancellationToken.None
        )

    /// Begin a response, and run what pushes its body. At most one piece waits for the reader, so the push after it is
    /// held until the reader takes one.
    let private stream
        (fails: exn -> unit)
        (status: int)
        (headers: (string * string) list)
        (push: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>)
        : HttpByteStream =
        let pieces = Channel.CreateBounded<byte[]> 1
        let left = new CancellationTokenSource()

        /// The bytes are copied: the function may use them again once its push has been answered, and a client keeps what
        /// it is given. A piece of no bytes has nothing to deliver, and does not end the body.
        let send (piece: ReadOnlyMemory<byte>) : Async<bool> = async {
            return!
                task {
                    try
                        if not piece.IsEmpty then
                            do! pieces.Writer.WriteAsync(piece.ToArray(), left.Token)

                        return not left.IsCancellationRequested
                    with
                    | :? OperationCanceledException
                    | :? ChannelClosedException -> return false
                }
                |> Async.AwaitTask
        }

        let run () : Task = backgroundTask {
            try
                if not left.IsCancellationRequested then
                    do! push send |> Async.StartAsTask

                pieces.Writer.TryComplete() |> ignore
            with why ->
                fails why

                pieces.Writer.TryComplete(IOException "the body was cut off: what pushed it raised")
                |> ignore
        }

        /// The next piece, or what ended the body before its end. A task would hand that over inside another exception.
        let read () : Task<Result<byte[] option, exn>> = task {
            try
                let! isMore = pieces.Reader.WaitToReadAsync left.Token

                if isMore then
                    let! piece = pieces.Reader.ReadAsync left.Token
                    return Ok(Some piece)
                else
                    return Ok None
            with why ->
                return Error why
        }

        run () |> ignore

        HttpByteStream.guard {
            HttpByteStream.StatusCode = status
            Headers = headers
            Next =
                fun () -> async {
                    match! read () |> Async.AwaitTask with
                    | Ok piece -> return piece
                    | Error why -> return raise why
                }
            Abandon = left.Cancel
        }

    /// Begin the answer to a request with this method, as a client reads it: without the lines that are the server's, and
    /// without the spaces and tabs at the ends of a content, which a client of HTTP/1.1 takes for none of it; with the
    /// length of a body that is all there, and with no body where the method or the status has none. What would
    /// push one is then not run.
    let rec begin'
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (method: string)
        (response: Response)
        : HttpByteStream =
        let lines = response.Headers |> List.filter (isServers >> not)

        match lines |> List.tryFind (isWritten >> not) with
        | Some refused ->
            tell host (InvalidOperationException $"a server does not write what the header line {refused.Field} holds")
            begin' host method (Response.ofTold Told.Failed)
        | None ->
            let isHead = method = "HEAD"

            let hasBody =
                not isHead
                && response.Status <> 204
                && response.Status <> 205
                && response.Status <> 304

            let length =
                match response.Status, response.Body with
                | 204, _ -> None
                | 205, _ -> if isHead then None else Some 0
                | _, ResponseBody.Whole bytes when hasBody || (isHead && not bytes.IsEmpty) -> Some bytes.Length
                | _ -> None

            let push =
                match response.Body with
                | _ when not hasBody -> fun _ -> async.Return()
                | ResponseBody.Whole bytes -> fun send -> send bytes |> Async.Ignore
                | ResponseBody.Pushed push -> push

            stream
                (tell host)
                response.Status
                [
                    for line in lines do
                        line.Field, Line.bare line.Content

                    for length in Option.toList length do
                        "Content-Length", string length
                ]
                push
