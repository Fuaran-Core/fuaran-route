// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System

/// The body of a response.
[<RequireQualifiedAccess>]
type ResponseBody =
    /// All of it. No bytes is no body.
    | Whole of ReadOnlyMemory<byte>
    /// Pushed piece by piece by this function, which is given the function that sends one. Sending is awaited. It
    /// answers true where the server took the piece and had not said that the client is gone. That does not say that the
    /// client has the piece, and some may be answered so after the client has gone. False is final: nothing more is sent,
    /// and every later one is answered false.
    ///
    /// **It is run only once its response has been begun**, and so not for `HEAD` or a status with no body, nor where the
    /// client has gone or the response is not to be written. What it needs, it opens itself: a handler that leaves
    /// something open for it to release leaves it open for good where it is not run.
    | Pushed of ((ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>)

/// A response, as a server is to write it.
type Response = {
    /// From 200 to 599.
    Status: int
    /// Header lines, in order. How the body is framed is the server's to say.
    Headers: HeaderField list
    Body: ResponseBody
}

[<RequireQualifiedAccess>]
module Response =

    let private refusal (status: int) (headers: HeaderField list) : Response = {
        Status = status
        Headers = headers
        Body = ResponseBody.Whole ReadOnlyMemory.Empty
    }

    /// The response to a refusal, by what the client is told and by nothing else. It has no body.
    let ofTold (told: Told) : Response =
        match told with
        | Told.BadRequest -> refusal 400 []
        | Told.SignIn -> refusal 401 []
        | Told.Forbidden -> refusal 403 []
        | Told.NotFound -> refusal 404 []
        | Told.MethodNotAllowed allowed ->
            refusal 405 [
                {
                    Field = "Allow"
                    Content = allowed |> Set.toList |> List.map Method.write |> String.concat ", "
                }
            ]
        | Told.BodyTooLarge -> refusal 413 []
        | Told.TooManyRequests -> refusal 429 []
        | Told.HeadersTooLarge -> refusal 431 []
        | Told.Failed -> refusal 500 []
        | Told.TimedOut -> refusal 503 []

    /// Whether a header line is the server's to write: `Content-Length` and `Transfer-Encoding`, which say how the
    /// message is framed, and `Connection`, which says what becomes of its connection. A name is the same in any case. A
    /// server drops such a line of a response, and writes its own.
    let isServersOwn (header: HeaderField) : bool =
        [ "Content-Length"; "Transfer-Encoding"; "Connection" ]
        |> List.exists (fun name -> String.Equals(name, header.Field, StringComparison.OrdinalIgnoreCase))

    /// Whether the response to a request with this method has a body, where it has this status, from 200 to 599. None has
    /// one to `HEAD`, nor with 204, 205 or 304: a server then writes no byte of what the response holds, and does not run
    /// what would push it. The method is compared with regard to case, as HTTP compares it.
    ///
    /// It does not know `CONNECT`, which no row takes: HTTP gives a response to it from 200 to 299 no body, and this can
    /// say that it has one.
    let hasBody (method: string) (status: int) : bool =
        method <> "HEAD" && status <> 204 && status <> 205 && status <> 304

    /// The length a server says in `Content-Length` where it answers a request with this method, or none where it says
    /// none. It is that of a body that is all there. Of the responses with no body, one with 205 says 0, and one to `HEAD`
    /// says the length of the bytes it holds and does not send, if there are any and its status is not 204, which has no
    /// length.
    ///
    /// It does not know `CONNECT` either: HTTP gives a response to it from 200 to 299 no length, and this can say one.
    let contentLength (method: string) (response: Response) : int option =
        match response.Status, response.Body with
        | 204, _ -> None
        | 205, _ -> Some 0
        | status, ResponseBody.Whole bytes when hasBody method status || (method = "HEAD" && not bytes.IsEmpty) ->
            Some bytes.Length
        | _ -> None

    /// A character of a header's name.
    let private isNameChar (c: char) =
        Char.IsAsciiLetterOrDigit c || "!#$%&'*+-.^_`|~".Contains c

    /// Whether a header line can be written as one line. One that holds a line's end would begin another line, or the
    /// body, with text the handler may have had from a client.
    let private isOneLine (header: HeaderField) =
        not (String.IsNullOrEmpty header.Field)
        && not (isNull header.Content)
        && String.forall isNameChar header.Field
        && not (header.Content.AsSpan().ContainsAny('\r', '\n', '\000'))

    /// The same function to send a piece, which sends nothing once it has answered that the client is gone.
    let private untilGone (send: ReadOnlyMemory<byte> -> Async<bool>) : ReadOnlyMemory<byte> -> Async<bool> =
        let isGone = ref false

        fun piece -> async {
            if isGone.Value then
                return false
            else
                let! isThere = send piece
                isGone.Value <- not isThere
                return isThere
        }

    /// A response the application made, as it is given to the server. It raises for one that cannot be written.
    let internal given (response: Response) : Response =
        if
            response.Status < 200
            || response.Status > 599
            || not (List.forall isOneLine response.Headers)
            || isNull (box response.Body)
        then
            invalidOp "a response has a status outside 200 to 599, a header that is not one line, or no body"

        match response.Body with
        | ResponseBody.Whole _ -> response
        | ResponseBody.Pushed push -> {
            response with
                Body = ResponseBody.Pushed(untilGone >> push)
          }
