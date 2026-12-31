// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The servings of the corpus sent over HTTP/1.1. The runner of the corpus takes what serves a request as a value, and
/// here that is a server and a socket. A test of another server gives the function that starts it, and nothing else.
module Fuaran.Route.AspNetCore.Tests.OverSocket

open System
open Fuaran.Route
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Wire

/// A server that runs until it is disposed of.
type Running =
    inherit IDisposable
    abstract Port: int

/// Start a server that serves a table.
type Start<'principal, 'scope, 'requirement> =
    ServeHost<'principal, 'scope, 'requirement> -> ServedSurface<'principal, 'scope, 'requirement> -> Running

let private orEmpty (text: string) = if isNull text then "" else text

/// Every piece of a request's body that is not empty. An empty piece has no form of its own in HTTP/1.1.
let private piecesOf (request: ServerRequest) : string list =
    let rec next read =
        match Served.within (request.ReadPiece()) with
        | None -> List.rev read
        | Some piece when piece.IsEmpty -> next read
        | Some piece -> next (Served.textOf piece :: read)

    next []

/// Send a request, a piece of its body in each write. A body that no header of the request announces is sent in chunks,
/// under the header that says so.
let send (connection: Connection) (request: ServerRequest) : unit =
    let head = request.Head
    let pieces = piecesOf request

    let isChunked =
        not pieces.IsEmpty && (contentsOf "Content-Length" head.Headers).IsEmpty

    let headers = [
        for header in head.Headers do
            orEmpty header.Field, orEmpty header.Content

        if isChunked then
            "Transfer-Encoding", "chunked"
    ]

    connection.Send(requestOf (orEmpty head.Method) (orEmpty head.Target) headers)

    for piece in pieces do
        connection.Send(
            if isChunked then
                $"%x{piece.Length}\r\n{piece}\r\n"
            else
                piece
        )

    if isChunked then
        connection.Send "0\r\n\r\n"

/// The lines a server adds to a response of the library.
let private isServers (header: HeaderField) =
    [ "Content-Length"; "Transfer-Encoding"; "Connection"; "Date"; "Server" ]
    |> List.exists (fun name -> String.Equals(name, header.Field, StringComparison.OrdinalIgnoreCase))

/// What serves a request, for `Served.serve`: a server started for it, and a socket.
let library (start: Start<'principal, 'scope, 'requirement>) : Served.Library<'principal, 'scope, 'requirement> =
    fun host served request -> async {
        use running = start host served
        use connection = new Connection(running.Port)
        send connection request

        return
            match connection.ReadTo(orEmpty request.Head.Method) with
            | None -> failwith "the server ended the connection with no response"
            | Some came -> {
                Status = came.Status
                Headers = came.Headers |> List.filter (isServers >> not)
                Body = ResponseBody.Whole(Served.bytesOf came.Body)
              }
    }

/// The servings HTTP/1.1 cannot say, each with what is answered in their place. A body is always announced in it, so a
/// row that takes none refuses it by its header. A body that is shorter than its header says is one that was cut off, and
/// what comes after the length it says is another request.
let saidOtherwise: Map<string, int option * string> =
    Map [
        "a header told of a longer body, which decides nothing", (None, "")
        "a header told of a shorter body, which is counted all the same", (Some 200, "a")
        "a row that takes no body, and one byte that no header told of", (Some 413, "")
    ]

/// What can be compared of a serving over a socket. A body arrives in pieces of the server's own, so its text is compared
/// as one, and how much of a body past the limit was handed on before the piece that went past it is not compared.
let comparable (found: Served.Found<string, string>) =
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
