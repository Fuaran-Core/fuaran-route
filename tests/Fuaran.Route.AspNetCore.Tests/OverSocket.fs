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
