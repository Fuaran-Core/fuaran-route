// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// A client that sends the bytes it is given and reads what comes back. The base library's client writes a request line
/// of its own, and joins and drops header lines, so it cannot send what these tests are about.
module Fuaran.Route.AspNetCore.Tests.Wire

open System
open System.Globalization
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open Fuaran.Route

/// A response as it came.
type Came = {
    Status: int
    /// Each header line, in order.
    Headers: HeaderField list
    Body: string
    /// Whether the body came to its end, as its framing says. A body that was cut off did not.
    IsWhole: bool
}

let private sameName (name: string) (other: string) =
    String.Equals(name, other, StringComparison.OrdinalIgnoreCase)

let contentsOf (name: string) (headers: HeaderField list) : string list =
    headers
    |> List.filter (fun header -> sameName name header.Field)
    |> List.map _.Content

/// One character is one byte, so that a test can write any byte.
let private latin = Encoding.Latin1

/// Run a read, and answer `ended` where the other end reset the connection. A read that waited too long still raises.
let private orAtReset (ended: 'read) (read: unit -> 'read) : 'read =
    try
        read ()
    with :? IOException as why when
        (match why.InnerException with
         | :? SocketException as inner ->
             inner.SocketErrorCode = SocketError.ConnectionReset
             || inner.SocketErrorCode = SocketError.ConnectionAborted
         | _ -> false) ->
        ended

/// One connection to a server on this machine. A read waits up to two minutes, which only fails a run that would never
/// end.
[<Sealed>]
type Connection(port: int) =
    let client = new TcpClient(ReceiveTimeout = 120000, SendTimeout = 120000)
    do client.Connect(IPAddress.Loopback, port)
    let stream = client.GetStream()
    let incoming = new BufferedStream(stream)

    let readByte () = orAtReset -1 incoming.ReadByte

    let readLine () : string option =
        let line = StringBuilder()

        let rec next () =
            match readByte () with
            | -1 -> None
            | 10 -> Some(line.ToString().TrimEnd '\r')
            | byte ->
                line.Append(char byte) |> ignore
                next ()

        next ()

    let readBytes (count: int) : string * bool =
        let bytes = Array.zeroCreate<byte> count

        let read =
            orAtReset 0 (fun () -> incoming.ReadAtLeast(bytes.AsSpan(), count, false))

        latin.GetString(bytes, 0, read), read = count

    let readToEnd () : string =
        use rest = new StreamReader(incoming, latin, false, 1024, true)
        rest.ReadToEnd()

    member _.Socket = client.Client
    member _.Send(bytes: byte[]) = stream.Write bytes
    member _.Send(text: string) = stream.Write(latin.GetBytes text)

    /// The status and the header lines of the next response, or none where the connection ended.
    member _.ReadHead() : (int * HeaderField list) option =
        let rec headers read =
            match readLine () with
            | None
            | Some "" -> List.rev read
            | Some line ->
                let colon = line.IndexOf ':'

                headers (
                    {
                        Field = line.Substring(0, colon)
                        Content = line.Substring(colon + 1).Trim()
                    }
                    :: read
                )

        readLine () |> Option.map (fun line -> int (line.Split(' ').[1]), headers [])

    /// The next piece of a chunked body: its text, an empty text at the end of the body, or none where it was cut off.
    member _.ReadChunk() : string option =
        match readLine () with
        | None
        | Some "" -> None
        | Some size ->
            let text, isAll = readBytes (Int32.Parse(size, NumberStyles.HexNumber))

            match readLine () with
            | Some "" when isAll -> Some text
            | _ -> None

    /// Whether the server ended the connection, with nothing more sent. A reset is an end.
    member _.HasEnded() : bool = readByte () = -1

    /// The next response to a request with this method, or none where the connection ended before one.
    member this.ReadTo(method: string) : Came option =
        this.ReadHead()
        |> Option.map (fun (status, headers) ->
            let rec chunks (read: StringBuilder) =
                match this.ReadChunk() with
                | None -> read.ToString(), false
                | Some "" -> read.ToString(), true
                | Some text -> chunks (read.Append text)

            let body, isWhole =
                match contentsOf "Transfer-Encoding" headers, contentsOf "Content-Length" headers with
                | _ when method = "HEAD" || status = 204 || status = 304 -> "", true
                | _ :: _, _ -> chunks (StringBuilder())
                | [], [ length ] -> readBytes (int length)
                // The end of the connection is the end of the body, so nothing tells a whole one from one cut off.
                | _ -> readToEnd (), false

            {
                Status = status
                Headers = headers
                Body = body
                IsWhole = isWhole
            })

    member this.Read() : Came option = this.ReadTo "GET"

    interface IDisposable with
        member _.Dispose() = client.Dispose()

/// A request with no body, as it is sent.
let requestOf (method: string) (target: string) (headers: (string * string) list) : string =
    let lines = headers |> List.map (fun (name, content) -> $"{name}: {content}\r\n")
    String.concat "" [ $"{method} {target} HTTP/1.1\r\n"; yield! lines; "\r\n" ]

/// Send one request on a connection of its own, and read what comes back.
let exchange (port: int) (request: string) : Came option =
    use connection = new Connection(port)
    connection.Send request
    connection.Read()
