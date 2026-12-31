// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// One HTTP/2 request written by hand over cleartext, field by field. The base library's client checks and joins fields,
/// so it cannot send these.
module Fuaran.Route.AspNetCore.Tests.Http2Wire

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text

/// What became of the request on the wire.
[<RequireQualifiedAccess>]
type Became =
    | Answered
    /// The server reset the stream, or ended the connection.
    | Reset

let private frame (kind: byte) (flags: byte) (stream: byte) (payload: byte[]) : byte[] =
    let length = payload.Length

    Array.append
        [|
            byte (length >>> 16)
            byte (length >>> 8)
            byte length
            kind
            flags
            0uy
            0uy
            0uy
            stream
        |]
        payload

/// A length in the seven bits HPACK gives it, with the bytes that follow where it needs more.
let private lengthOf (length: int) : byte[] =
    if length < 127 then
        [| byte length |]
    else
        let rec rest (left: int) = [
            if left < 128 then
                byte left
            else
                byte (left ||| 128)
                yield! rest (left >>> 7)
        ]

        Array.ofList (127uy :: rest (length - 127))

let private text (value: string) : byte[] =
    let bytes = Encoding.Latin1.GetBytes value
    Array.append (lengthOf bytes.Length) bytes

/// Send a request of these fields and no body, each a field of its own, and wait until it is answered or reset.
let send (port: int) (fields: (string * string) list) : Became =
    use client = new TcpClient(ReceiveTimeout = 120000)
    client.Connect(IPAddress.Loopback, port)
    use stream = client.GetStream()

    // Each field is written out, under a name that is written out, and is put in no table.
    let block =
        fields
        |> List.map (fun (name, value) -> Array.concat [ [| 0uy |]; text name; text value ])
        |> Array.concat

    let request =
        Array.concat [
            Encoding.ASCII.GetBytes "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"
            frame 4uy 0uy 0uy [||]
            frame 1uy 5uy 1uy block
        ]

    stream.Write request

    let head = Array.zeroCreate<byte> 9

    let rec wait () =
        stream.ReadExactly(head.AsSpan())
        let length = (int head.[0] <<< 16) ||| (int head.[1] <<< 8) ||| int head.[2]
        stream.ReadExactly(Array.zeroCreate<byte>(length).AsSpan())

        match head.[3], head.[8] with
        | 1uy, 1uy -> Became.Answered
        | 3uy, 1uy
        | 7uy, _ -> Became.Reset
        | _ -> wait ()

    try
        wait ()
    with :? IOException ->
        Became.Reset

/// The fields of a GET of this target.
let getOf (target: string) : (string * string) list = [
    ":method", "GET"
    ":scheme", "http"
    ":authority", "app.example"
    ":path", target
]
