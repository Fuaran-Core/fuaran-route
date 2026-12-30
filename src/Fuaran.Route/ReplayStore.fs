// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System
open System.Collections.Generic

/// Where the records of keyed calls are kept. A store supplies these functions and decides nothing: each finds the
/// record under an id, applies the function of `Replay` that has its name, and keeps what that leaves. The instant is
/// the time now, and is passed in.
///
/// **Begin is one atomic act.** No other act on the id comes between its reading of the record and its writing. A store
/// that reads and then writes tells two attempts that come together to run, and the effect happens twice. Complete and
/// abandon are atomic for the same reason: one that is not can write over the record of another attempt.
///
/// A function that raises has not answered. A begin that did not answer is never told to run.
type ReplayStore<'reply> = {
    /// Begin a call: `Replay.onBegin`, with an attempt that no begin was ever given before.
    Begin: ReplayId -> ReplayCall -> DateTimeOffset -> Async<ReplayOutcome<'reply>>
    /// Complete an attempt with its reply, and keep the reply for this long: `Replay.onComplete`.
    Complete: ReplayId -> ReplayAttempt -> 'reply -> TimeSpan -> DateTimeOffset -> Async<ReplayHold>
    /// Abandon an attempt whose handler had no effect: `Replay.onAbandon`.
    Abandon: ReplayId -> ReplayAttempt -> DateTimeOffset -> Async<ReplayHold>
}

/// Records kept in memory, for tests and for an application that is one process. They do not survive the process, and
/// another process does not see them: after a restart, or beside a second process, a key runs again.
///
/// Records that have ended are removed as others are added. There is **no limit** on those that have not: a client
/// chooses its keys, so an application limits how many calls a client makes. A reply is given back as the same object.
[<Sealed>]
type ReplayMemory<'reply>() =
    let records = Dictionary<ReplayId, ReplayRecord<'reply>>()

    /// How many records there are when those that have ended are next looked for. It is twice what was left the last
    /// time, so looking costs each act a constant on average.
    let mutable crowded = 64

    let change
        (id: ReplayId)
        (now: DateTimeOffset)
        (act: DateTimeOffset -> ReplayRecord<'reply> option -> ReplayRecord<'reply> option * 'answer)
        : Async<'answer> =
        async {
            return
                lock records (fun () ->
                    if records.Count >= crowded then
                        for KeyValue(id, record) in records do
                            if Replay.hasEnded now record then
                                records.Remove id |> ignore

                        crowded <- max 64 (2 * records.Count)

                    let found =
                        match records.TryGetValue id with
                        | true, record -> Some record
                        | _ -> None

                    let left, answer = act now found

                    match left with
                    | Some record -> records.[id] <- record
                    | None -> records.Remove id |> ignore

                    answer)
        }

    /// How many records are held, with those that have ended and are not yet removed.
    member _.Count = lock records (fun () -> records.Count)

    member _.Store: ReplayStore<'reply> = {
        // The attempt is made where the act is done, so a computation that is run twice is two attempts.
        Begin =
            fun id call now -> change id now (fun now found -> Replay.onBegin call (ReplayAttempt.create ()) now found)
        Complete = fun id attempt reply keepFor now -> change id now (Replay.onComplete attempt reply keepFor)
        Abandon = fun id attempt now -> change id now (Replay.onAbandon attempt)
    }
