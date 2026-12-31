// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.Testing

open System
open System.Threading
open System.Threading.Tasks

/// A clock that stands still until it is moved, with the timers that go by it: for a row's time limit, and for the
/// instants a replay record is given.
///
/// A timer runs inside `Advance` and nowhere else. So one with a wait of zero, which the system's clock runs at once, is
/// due now and waits for the next `Advance`, which can be of zero. A wait that is negative or longer than the system's
/// timers take is refused, and so is a timer that repeats.
[<Sealed>]
type ManualTime(start: DateTimeOffset) =
    inherit TimeProvider()

    let gate = obj ()
    let mutable passed = TimeSpan.Zero
    let mutable created = 0

    /// Every timer that is not disposed, by its place in the order of creation: when it is due, if it waits, and what it
    /// does.
    let mutable timers: Map<int, TimeSpan option * (unit -> unit)> = Map.empty

    /// Refuse what the system's timers refuse, and a timer that repeats.
    let refuseIfNoWait (due: TimeSpan) (period: TimeSpan) =
        if
            due <> Timeout.InfiniteTimeSpan
            && (due < TimeSpan.Zero || due.TotalMilliseconds > 4294967294.)
        then
            raise (ArgumentOutOfRangeException(nameof due))

        if period <> Timeout.InfiniteTimeSpan && period <> TimeSpan.Zero then
            raise (NotSupportedException "a timer of this clock does not repeat")

    /// Wait for a timer to be due, in place of what it waited for before.
    let set (timer: int) (due: TimeSpan) (act: unit -> unit) =
        let at =
            if due = Timeout.InfiniteTimeSpan then
                None
            else
                Some(passed + due)

        timers <- timers.Add(timer, (at, act))

    /// Move the clock to the timer that is due next, if one is due by then, and answer what it does. Move it all the way
    /// if none is. A timer may have moved the clock further itself, and it never goes back.
    let next (until: TimeSpan) : (unit -> unit) option =
        lock gate (fun () ->
            let due = [
                for KeyValue(timer, (at, act)) in timers do
                    match at with
                    | Some at when at <= until -> at, timer, act
                    | _ -> ()
            ]

            match due with
            | [] ->
                passed <- max passed until
                None
            | _ ->
                // The first of the earliest, so the one that was created first.
                let at, timer, act = due |> List.minBy (fun (at, _, _) -> at)
                passed <- max passed at
                timers <- timers.Add(timer, (None, act))
                Some act)

    /// A clock that starts at the first instant of 1970.
    new() = ManualTime DateTimeOffset.UnixEpoch

    override _.TimestampFrequency = TimeSpan.TicksPerSecond
    override _.GetTimestamp() = lock gate (fun () -> passed.Ticks)
    override _.GetUtcNow() = lock gate (fun () -> start + passed)

    override _.CreateTimer(callback, state, due, period) =
        refuseIfNoWait due period
        let act () = callback.Invoke state

        let timer =
            lock gate (fun () ->
                created <- created + 1
                set created due act
                created)

        let dispose () =
            lock gate (fun () -> timers <- timers.Remove timer)

        { new ITimer with
            member _.Change(due, period) =
                refuseIfNoWait due period

                lock gate (fun () ->
                    let isThere = timers.ContainsKey timer

                    if isThere then
                        set timer due act

                    isThere)

            member _.Dispose() = dispose ()

            member _.DisposeAsync() =
                dispose ()
                ValueTask.CompletedTask
        }

    /// How many timers wait.
    member _.Waiting =
        lock gate (fun () -> timers |> Map.filter (fun _ (at, _) -> at.IsSome) |> Map.count)

    /// Move the clock forward by this much, and run what comes due before this returns: in the order of the times, and of
    /// creation where two are one, each while the clock reads its own time. A timer that is set on the way runs too if it
    /// comes due, so one that always sets itself again with no wait never lets this return. What a timer raises is raised
    /// here, and the clock then stands at the time of that timer.
    member _.Advance(time: TimeSpan) : unit =
        if time < TimeSpan.Zero then
            raise (ArgumentOutOfRangeException(nameof time))

        let until = lock gate (fun () -> passed + time)

        let rec run () =
            match next until with
            | Some act ->
                act ()
                run ()
            | None -> ()

        run ()
