// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.Testing

open System
open System.Threading
open System.Threading.Tasks

/// A clock that stands still until it is moved, with the timers that go by it: for a row's time limit, and for the
/// instants a replay record is given. It refuses a wait the system's own timers refuse, and a timer that repeats.
[<Sealed>]
type ManualTime(start: DateTimeOffset) =
    inherit TimeProvider()

    let gate = obj ()
    let mutable passed = TimeSpan.Zero
    let mutable timers: (obj * TimeSpan * (unit -> unit)) list = []

    let remove (timer: obj) =
        lock gate (fun () ->
            timers <-
                timers
                |> List.filter (fun (other, _, _) -> not (obj.ReferenceEquals(other, timer))))

    /// Wait for a timer to be due, in place of what it waited for before.
    let set (timer: obj) (due: TimeSpan) (period: TimeSpan) (act: unit -> unit) =
        if due.TotalMilliseconds > 4294967294. then
            raise (ArgumentOutOfRangeException(nameof due))

        if period <> Timeout.InfiniteTimeSpan && period <> TimeSpan.Zero then
            raise (NotSupportedException "a timer of this clock does not repeat")

        lock gate (fun () ->
            remove timer

            if due <> Timeout.InfiniteTimeSpan then
                timers <- (timer, passed + due, act) :: timers)

    /// A clock that starts at the first instant of 1970.
    new() = ManualTime DateTimeOffset.UnixEpoch

    override _.TimestampFrequency = TimeSpan.TicksPerSecond
    override _.GetTimestamp() = lock gate (fun () -> passed.Ticks)
    override _.GetUtcNow() = lock gate (fun () -> start + passed)

    override _.CreateTimer(callback, state, due, period) =
        let act () = callback.Invoke state

        let timer =
            { new ITimer with
                member timer.Change(due, period) =
                    set timer due period act
                    true

                member timer.Dispose() = remove timer

                member timer.DisposeAsync() =
                    remove timer
                    ValueTask.CompletedTask
            }

        set timer due period act
        timer

    /// How many timers wait.
    member _.Waiting = lock gate (fun () -> timers.Length)

    /// Move the clock, and do what has come due before this returns.
    member _.Advance(time: TimeSpan) : unit =
        let due =
            lock gate (fun () ->
                passed <- passed + time
                let due, waiting = timers |> List.partition (fun (_, at, _) -> at <= passed)
                timers <- waiting
                due)

        for _, _, act in due do
            act ()
