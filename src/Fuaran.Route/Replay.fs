// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System
open System.Buffers.Binary
open System.Security.Cryptography

/// The key a client gives one call, and sends with every attempt of it. Only `ReplayKey.read` makes one.
[<Struct>]
type ReplayKey =
    private
    | ReplayKey of string

    member key.Text = let (ReplayKey text) = key in text

/// The caller a key belongs to, by a text that names one caller and no other. Only `ReplayScope.ofCaller` makes one.
[<Struct>]
type ReplayScope =
    private
    | ReplayScope of string

    member scope.Text = let (ReplayScope text) = scope in text

/// What a record is kept under. Two callers may use one key, so neither half names a record alone.
[<Struct>]
type ReplayId = { Scope: ReplayScope; Key: ReplayKey }

/// A digest of what is called and of its arguments. It has a type of its own, so the arguments cannot be passed in its
/// place.
[<Struct>]
type ReplayDigest =
    private
    | ReplayDigest of string

    /// 64 characters, each a digit or `a` to `f`.
    member digest.Text = let (ReplayDigest text) = digest in text

/// One attempt at a call. No two begins are given the same one, whatever became of the first.
[<Struct>]
type ReplayAttempt = ReplayAttempt of Guid

/// The key of a call.
[<RequireQualifiedAccess>]
module ReplayKey =

    let private isKeyChar (c: char) =
        Char.IsAsciiLetterOrDigit c || c = '-' || c = '.' || c = '_' || c = '~'

    /// A key is 1 to 256 characters, each an ASCII letter, a digit, `-`, `.`, `_` or `~`. Any other text is no key: it
    /// is not trimmed, cut or folded into one.
    let read (text: string) : ReplayKey option =
        if
            not (isNull text)
            && text.Length >= 1
            && text.Length <= 256
            && String.forall isKeyChar text
        then
            Some(ReplayKey text)
        else
            None

/// The caller a key belongs to.
[<RequireQualifiedAccess>]
module ReplayScope =

    /// The scope of a caller the application identified. A blank text names nobody and is no scope. A caller nobody
    /// identified has none, so its key is not kept: do not make up a name that two such callers would share, because
    /// one could then be answered with the other's reply.
    let ofCaller (name: string) : ReplayScope option =
        if String.exists (fun c -> c > ' ') name then
            Some(ReplayScope name)
        else
            None

/// The digest of a call.
[<RequireQualifiedAccess>]
module ReplayDigest =

    /// Which form of digest this is.
    let private mark = "route-replay-1"B

    /// The digest of a call: what is called, and the bytes of the arguments in their one canonical spelling. The same
    /// arguments spelt in two ways have two digests, and a null is read as empty.
    let compute (called: string) (arguments: byte[]) : ReplayDigest =
        use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256

        // Each part has its length before it, so no two calls give the hash the same bytes.
        for part in
            [
                mark
                [|
                    for c in (if isNull called then "" else called) do
                        byte (int c >>> 8)
                        byte c
                |]
                (if isNull arguments then [||] else arguments)
            ] do
            let length = Array.zeroCreate 8
            BinaryPrimitives.WriteInt64BigEndian(Span length, int64 part.Length)
            hash.AppendData length
            hash.AppendData part

        ReplayDigest(Convert.ToHexStringLower(hash.GetHashAndReset()))

    /// Read a digest a store kept as text.
    let read (text: string) : ReplayDigest option =
        if
            not (isNull text)
            && text.Length = 64
            && String.forall Char.IsAsciiHexDigitLower text
        then
            Some(ReplayDigest text)
        else
            None

/// An attempt's identity.
[<RequireQualifiedAccess>]
module ReplayAttempt =

    /// A random identity, for a store to give a begin.
    let create () : ReplayAttempt = ReplayAttempt(Guid.NewGuid())

/// What is kept of a keyed call. A call nothing is kept of has no record. From its `ends` on, a record is as none.
[<RequireQualifiedAccess>]
type ReplayRecord<'reply> =
    /// An attempt was told to run, and has not said how it ended. From `deadline` to `ends` its outcome is unknown.
    | InFlight of digest: ReplayDigest * attempt: ReplayAttempt * deadline: DateTimeOffset * ends: DateTimeOffset
    /// The attempt that ran completed with this reply.
    | Stored of digest: ReplayDigest * reply: 'reply * ends: DateTimeOffset

/// What a second attempt is told while the first is in flight.
[<RequireQualifiedAccess>]
type ReplayInFlight =
    /// To wait, and to begin again later.
    | Wait
    /// That it is refused.
    | Refuse

/// What follows when an attempt's time has passed and it has not said how it ended. The process may have stopped after
/// the handler had its effect, so neither choice is safe for every call, and there is no default.
[<RequireQualifiedAccess>]
type ReplayOverdue =
    /// The next attempt runs. The effect may happen twice.
    | RunAgain
    /// No attempt runs for this long after the deadline, and each is told that the outcome of the first is unknown. The
    /// effect may have happened or not, and the call may stay unanswered.
    | OutcomeUnknown of keepFor: TimeSpan

/// A keyed call, as a store is asked to begin it.
type ReplayCall = {
    Digest: ReplayDigest
    WhileInFlight: ReplayInFlight
    /// How long an attempt has, from its begin. Give it more than the handler can take.
    AttemptTime: TimeSpan
    WhenOverdue: ReplayOverdue
}

/// What a begin is answered.
[<RequireQualifiedAccess>]
type ReplayOutcome<'reply> =
    /// Run the handler, and then complete or abandon this attempt.
    | Run of ReplayAttempt
    /// The call was made before, and this was its reply. Nothing runs.
    | Reply of 'reply
    /// The first attempt is in flight: begin again later. The library starts no timer.
    | Wait
    /// The first attempt is in flight, and this one is refused.
    | InFlight
    /// The first attempt's time passed and it did not say how it ended. Nothing runs.
    | OutcomeUnknown
    /// The key was used for another call. Nothing runs.
    | OtherCall

/// Whether an attempt still held the record when it completed or abandoned.
[<RequireQualifiedAccess>]
type ReplayHold =
    /// It did, and the change was made.
    | Held
    /// It did not: its record ended, another attempt has it, or it said how it ended already. Nothing changed.
    | NotHeld

/// The change each act makes to the record it finds: the record it leaves, and what it answers. These are pure, and
/// they are stated here once. A store applies one to the record under a key as a single atomic act: in a transaction,
/// or under a lock.
[<RequireQualifiedAccess>]
module Replay =

    /// The instant a duration after another. Less than nothing is nothing, and no instant is past the last there is.
    let private later (now: DateTimeOffset) (duration: TimeSpan) : DateTimeOffset =
        let now = now.ToUniversalTime()

        if duration <= TimeSpan.Zero then
            now
        elif duration > DateTimeOffset.MaxValue - now then
            DateTimeOffset.MaxValue
        else
            now + duration

    /// Whether a record has ended, and so is as none. A store may remove one that has: no later answer changes.
    let hasEnded (now: DateTimeOffset) (record: ReplayRecord<'reply>) : bool =
        match record with
        | ReplayRecord.InFlight(ends = ends)
        | ReplayRecord.Stored(ends = ends) -> now >= ends

    /// Begin, by an attempt no other begin was given. Where nothing is kept, the attempt is in flight and is told to
    /// run. Otherwise the record stays as it is, and the answer says what it is: another digest is refused before
    /// anything else is read.
    let onBegin
        (call: ReplayCall)
        (attempt: ReplayAttempt)
        (now: DateTimeOffset)
        (found: ReplayRecord<'reply> option)
        : ReplayRecord<'reply> option * ReplayOutcome<'reply> =
        match found with
        | Some record when not (hasEnded now record) ->
            found,
            (match record with
             | ReplayRecord.InFlight(digest = digest)
             | ReplayRecord.Stored(digest = digest) when digest <> call.Digest -> ReplayOutcome.OtherCall
             | ReplayRecord.Stored(reply = reply) -> ReplayOutcome.Reply reply
             | ReplayRecord.InFlight(deadline = deadline) when now >= deadline -> ReplayOutcome.OutcomeUnknown
             | ReplayRecord.InFlight _ ->
                 match call.WhileInFlight with
                 | ReplayInFlight.Wait -> ReplayOutcome.Wait
                 | ReplayInFlight.Refuse -> ReplayOutcome.InFlight)
        | _ ->
            let deadline = later now call.AttemptTime

            let ends =
                match call.WhenOverdue with
                | ReplayOverdue.RunAgain -> deadline
                | ReplayOverdue.OutcomeUnknown keepFor -> later deadline keepFor

            Some(ReplayRecord.InFlight(call.Digest, attempt, deadline, ends)), ReplayOutcome.Run attempt

    /// The digest an attempt is in flight under, where it still is.
    let private heldBy (attempt: ReplayAttempt) (now: DateTimeOffset) (found: ReplayRecord<'reply> option) =
        match found with
        | Some(ReplayRecord.InFlight(digest, holder, _, ends)) when holder = attempt && now < ends -> Some digest
        | _ -> None

    /// Complete, with the reply and how long it is kept. The handler answered, whatever it answered.
    let onComplete
        (attempt: ReplayAttempt)
        (reply: 'reply)
        (keepFor: TimeSpan)
        (now: DateTimeOffset)
        (found: ReplayRecord<'reply> option)
        : ReplayRecord<'reply> option * ReplayHold =
        match heldBy attempt now found with
        | Some digest -> Some(ReplayRecord.Stored(digest, reply, later now keepFor)), ReplayHold.Held
        | None -> found, ReplayHold.NotHeld

    /// Abandon: the handler had no effect, and the call may run again at once.
    let onAbandon
        (attempt: ReplayAttempt)
        (now: DateTimeOffset)
        (found: ReplayRecord<'reply> option)
        : ReplayRecord<'reply> option * ReplayHold =
        match heldBy attempt now found with
        | Some _ -> None, ReplayHold.Held
        | None -> found, ReplayHold.NotHeld
