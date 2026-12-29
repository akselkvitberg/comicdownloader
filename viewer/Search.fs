module comicviewer.Search

open System
open System.Text.RegularExpressions
open Catalog

// Lowercase words separated by single spaces. The text read from an image is broken
// into lines and full of punctuation that nobody types in a search.
let normalize (text: string) =
    Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim()

let private words (text: string) =
    text.Split(' ', StringSplitOptions.RemoveEmptyEntries)

let private searchText (strip: Strip) =
    strip.Text :: strip.Captions |> String.concat " " |> normalize

// True when one inserted, removed or replaced letter separates the two at most.
let private isClose (a: string) (b: string) =
    if abs (a.Length - b.Length) > 1 then
        false
    else
        let shared = Seq.zip a b |> Seq.takeWhile (fun (x, y) -> x = y) |> Seq.length
        let restA, restB = a.Substring shared, b.Substring shared

        if restA.Length = restB.Length then restA = "" || restA.Substring 1 = restB.Substring 1
        elif restA.Length > restB.Length then restA.Substring 1 = restB
        else restA = restB.Substring 1

// Short words have too many neighbours for a near match to mean anything.
let private minFuzzyLength = 5

// Finds the strips that contain every word of the query, also as part of a word. When
// there are none, one misread letter per word is allowed.
let search (query: string) (strips: Strip list) =
    match words (normalize query) |> Array.toList with
    | [] -> strips
    | terms ->
        let candidates = strips |> List.map (fun strip -> strip, searchText strip)
        let contains (text: string) (term: string) = text.Contains(term, StringComparison.Ordinal)

        match candidates |> List.filter (fun (_, text) -> List.forall (contains text) terms) with
        | [] ->
            candidates
            |> List.filter (fun (_, text) ->
                let textWords = lazy (words text)

                terms
                |> List.forall (fun term ->
                    contains text term
                    || (term.Length >= minFuzzyLength && textWords.Value |> Array.exists (isClose term))))
            |> List.map fst
        | found -> List.map fst found
