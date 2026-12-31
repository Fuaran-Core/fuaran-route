// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.AspNetCore

open System
open System.Collections.Generic

/// A pushed response that is about to be opened.
type OpeningStream = {
    /// What it is closed by. None where the host named no key for it, and then no key closes it.
    Key: string option
    /// What `StreamRegister.ClosesSoFar` answered just before the caller of this request was identified.
    ClosesBefore: int64
    /// End the stream now. It can be called from any thread, more than once, and after the stream has ended.
    Close: unit -> unit
}

/// What a register answers for a stream.
[<RequireQualifiedAccess>]
type StreamRegistration =
    /// It is registered. The function takes it off again, and is called once, when the stream has ended.
    | Registered of takeOff: (unit -> unit)
    /// Its key is closed. Nothing of the response is then written, and the function that pushes is not run.
    | Refused

/// Where the open pushed responses of a host are kept, so that each can be closed by its key, as those of a session are
/// when it ends. A register supplies these functions, and keys are compared exactly.
///
/// **A key can be closed after the caller was identified and before the stream is registered.** `Register` then answers
/// `Refused`, or a session that has ended keeps a stream. A register that can look the key up does so once it has
/// registered the stream. One that cannot goes by `ClosesBefore`.
type StreamRegister = {
    /// How many keys have been closed until now. A register that looks its keys up may answer any number.
    ClosesSoFar: unit -> int64
    /// Register a stream before anything of it is written. One that raises has registered nothing, and the request is
    /// answered as a failure.
    Register: OpeningStream -> Async<StreamRegistration>
    /// Close every stream under a key.
    Close: string -> Async<unit>
}

/// The open streams of one process, in memory. Another process does not see them.
///
/// The last `remembered` keys that were closed are kept, so that a stream whose key was closed while its request was on
/// its way is refused. A key can be used again: a request whose caller is identified after the close is registered. Where
/// more keys than that were closed since a request's caller was identified, this cannot tell, and refuses its stream if
/// it has a key.
[<Sealed>]
type StreamMemory(remembered: int) =
    do ArgumentOutOfRangeException.ThrowIfNegative(remembered, nameof remembered)

    let gate = obj ()
    /// The streams under each key, each by a name of its own.
    let byKey = Dictionary<string, Dictionary<obj, OpeningStream>>()
    let mutable count = 0

    /// The count of closes when each remembered key was last closed, and the order they were closed in.
    let closedAt = Dictionary<string, int64>()
    let closed = Queue<struct (string * int64)>()
    let mutable closes = 0L
    /// The count of closes when the last key that is no longer remembered was closed.
    let mutable forgotten = 0L

    let isClosedSince (before: int64) (key: string) =
        forgotten > before
        || (match closedAt.TryGetValue key with
            | true, at -> at > before
            | _ -> false)

    let takeOff (key: string option) (name: obj) () =
        lock gate (fun () ->
            count <- count - 1

            match key with
            | Some key ->
                match byKey.TryGetValue key with
                | true, streams when streams.Remove name && streams.Count = 0 -> byKey.Remove key |> ignore
                | _ -> ()
            | None -> ())

    let register (stream: OpeningStream) =
        lock gate (fun () ->
            match stream.Key with
            | Some key when isClosedSince stream.ClosesBefore key -> StreamRegistration.Refused
            | key ->
                let name = obj ()
                count <- count + 1

                key
                |> Option.iter (fun key ->
                    match byKey.TryGetValue key with
                    | true, streams -> streams.Add(name, stream)
                    | _ -> byKey.Add(key, Dictionary [ KeyValuePair(name, stream) ]))

                StreamRegistration.Registered(takeOff key name))

    let close (key: string) =
        let streams =
            lock gate (fun () ->
                closes <- closes + 1L
                closedAt.[key] <- closes
                closed.Enqueue(struct (key, closes))

                while closed.Count > remembered do
                    let struct (oldest, at) = closed.Dequeue()
                    forgotten <- at

                    if closedAt.[oldest] = at then
                        closedAt.Remove oldest |> ignore

                match byKey.TryGetValue key with
                | true, streams -> List.ofSeq streams.Values
                | _ -> [])

        for stream in streams do
            stream.Close()

    /// How many streams are open, those with no key among them.
    member _.Count = lock gate (fun () -> count)

    member _.Register: StreamRegister = {
        ClosesSoFar = fun () -> lock gate (fun () -> closes)
        Register = fun stream -> async { return register stream }
        Close = fun key -> async { return close key }
    }
