// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System

/// The body of a response.
[<RequireQualifiedAccess>]
type ResponseBody =
    /// All of it. No bytes is no body.
    | Whole of ReadOnlyMemory<byte>
    /// Pushed piece by piece by this function, which is given the function that sends one. Sending is awaited, and
    /// answers whether the client is still there. Once it has answered that the client is gone, it sends nothing more.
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
