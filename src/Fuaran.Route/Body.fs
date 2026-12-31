// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System
open System.Threading

/// A request as a server gives it to be served: its head, and its body a piece at a time.
type ServerRequest = {
    Head: RequestHead
    /// The next piece of the body as it was sent, or none at its end. It is asked for one piece at a time, and only
    /// when something needs one, so a body nobody reads is not read. Its cancellation is asked for as soon as the
    /// request is answered. The bytes of a piece stay as they are until the next is asked for.
    ReadPiece: unit -> Async<ReadOnlyMemory<byte> option>
}

/// What a read of a body answers.
[<RequireQualifiedAccess>]
type BodyRead =
    /// The next piece. Its bytes stay as they are until the next read, so a handler that keeps them copies them.
    | Piece of ReadOnlyMemory<byte>
    /// The end: the whole of the body was handed on.
    | End
    /// Nothing more is handed on, because the request has been answered: more came than the row's limit, or the row's
    /// time ran out, or the handler answered already. What a handler answers after this goes nowhere.
    | Stopped

/// The body of an admitted request, under the limit of its row. A handler reads it if it wants it, one read after
/// another.
[<Sealed>]
type RequestBody
    internal
    (
        limit: uint64,
        readPiece: unit -> Async<ReadOnlyMemory<byte> option>,
        isAnswered: unit -> bool,
        refusePastLimit: unit -> unit,
        stopReading: CancellationToken
    ) =

    let gate = obj ()
    let mutable left = limit
    let mutable ended = false

    /// A piece's length is compared with what is left and then taken from it. Nothing is added up, so nothing wraps.
    let take (came: ReadOnlyMemory<byte> option) : BodyRead =
        lock gate (fun () ->
            match came with
            | _ when isAnswered () -> BodyRead.Stopped
            | None ->
                ended <- true
                BodyRead.End
            | Some piece when uint64 piece.Length <= left ->
                left <- left - uint64 piece.Length
                BodyRead.Piece piece
            | Some _ ->
                refusePastLimit ()
                BodyRead.Stopped)

    /// Ask the server under the cancellation of the reading, which ends with the request. A cancelled read is raised as
    /// any other failure is, so that it does not cancel the handler.
    let askServer =
        Async.FromContinuations(fun (came, failed, _) ->
            Async.StartWithContinuations(readPiece (), came, failed, failed, stopReading))

    /// Read the next piece. The piece that goes past the row's limit is not handed on, not even in part, and the
    /// request is refused at that moment, whatever its headers said and whatever the handler does next. Where the
    /// server fails to read, this raises what the server raised.
    member _.Read() : Async<BodyRead> = async {
        if isAnswered () then
            return BodyRead.Stopped
        elif ended then
            return BodyRead.End
        else
            try
                let! came = askServer
                return take came
            with _ when isAnswered () ->
                return BodyRead.Stopped
    }
