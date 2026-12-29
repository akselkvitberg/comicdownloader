module comicviewer.Cache

open System
open System.Threading
open System.Threading.Tasks

// Holds one value in memory and loads it again when it is asked for after it expired.
// Requests that arrive while it loads wait for the same load.
type Cache<'a>(load: unit -> Task<'a>, maxAge: 'a -> TimeSpan) =
    let gate = new SemaphoreSlim(1, 1)
    let mutable current: ('a * DateTimeOffset) option = None

    let fresh () =
        current
        |> Option.filter (fun (value, loadedAt) -> DateTimeOffset.UtcNow - loadedAt < maxAge value)
        |> Option.map fst

    member _.Get() =
        task {
            match fresh () with
            | Some value -> return value
            | None ->
                do! gate.WaitAsync()

                try
                    // Another request may have loaded it while this one waited.
                    match fresh () with
                    | Some value -> return value
                    | None ->
                        let! value = load ()
                        current <- Some(value, DateTimeOffset.UtcNow)
                        return value
                finally
                    gate.Release() |> ignore
        }
