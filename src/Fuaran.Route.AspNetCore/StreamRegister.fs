// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.AspNetCore

open System
open System.Collections.Generic
open Fuaran.Route

/// What a register answers for a stream.
[<RequireQualifiedAccess>]
type StreamRegistration =
    /// It is registered. The function takes it off again, and is called once, when the stream has ended.
    | Registered of takeOff: (unit -> unit)
    /// What it is closed by has closed. Nothing of the response is then written, and the function that pushes is not run.
    | Refused

/// A pushed response that is about to be opened.
type OpeningStream<'principal> = {
    /// Whom `Identify` answered, where it was somebody.
    Principal: 'principal option
    /// End the stream now. It can be called from any thread, more than once, and after the stream has ended.
    Close: unit -> unit
}

/// Where the open pushed responses of a host are kept, so that each can be closed: those of a session, when it ends. **What
/// a stream is closed by is the register's own to know**, and no second option of the adapter says it.
///
/// `StreamMemory` answers one for a single process. An application writes its own over what its processes share.
type StreamRegister<'principal> = {
    /// Begin a request, just before its caller is identified. What is answered registers a stream of that request, before
    /// anything of it is written, and is called where its response is pushed.
    ///
    /// **A session can end after its caller was identified and before the stream is registered.** The stream is then
    /// `Refused`, or a session that has ended keeps it. A register that can look the session up does so once it has
    /// registered the stream. One that cannot notes here what has been closed until now.
    ///
    /// Where either step raises, nothing stays registered and the request is answered as a failure.
    Begin: RequestHead -> Async<OpeningStream<'principal> -> Async<StreamRegistration>>
}

/// Registers of pushed responses.
[<RequireQualifiedAccess>]
module StreamRegister =

    /// For an application whose streams nothing closes: each ends by itself, or when its client leaves. **The stream of
    /// somebody who signs out stays open.**
    let closedByNothing<'principal> : StreamRegister<'principal> = {
        Begin = fun _ -> async { return fun _ -> async { return StreamRegistration.Registered ignore } }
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
    /// What closes the streams under each key, each by a name of its own.
    let byKey = Dictionary<string, Dictionary<obj, unit -> unit>>()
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

    /// Register a stream by what closes it. `before` is the count of closes when its request was begun.
    let register (before: int64) (key: string option) (close: unit -> unit) =
        lock gate (fun () ->
            match key with
            | Some key when isClosedSince before key -> StreamRegistration.Refused
            | _ ->
                let name = obj ()
                count <- count + 1

                key
                |> Option.iter (fun key ->
                    match byKey.TryGetValue key with
                    | true, streams -> streams.Add(name, close)
                    | _ -> byKey.Add(key, Dictionary [ KeyValuePair(name, close) ]))

                StreamRegistration.Registered(takeOff key name))

    /// How many streams are open, those with no key among them.
    member _.Count = lock gate (fun () -> count)

    /// Close every stream under a key. Keys are compared exactly.
    member _.Close(key: string) : unit =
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

        for close in streams do
            close ()

    /// The register for the adapter's options, in which a stream is closed by this key of its request and of whom it was
    /// identified as. One with no key is closed by none. The key decides nothing about access.
    member _.KeyedBy(key: RequestHead -> 'principal option -> string option) : StreamRegister<'principal> = {
        Begin =
            fun head -> async {
                let before = lock gate (fun () -> closes)
                return fun stream -> async { return register before (key head stream.Principal) stream.Close }
            }
    }
