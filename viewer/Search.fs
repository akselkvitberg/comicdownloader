module comicviewer.Search

open System
open System.Text.RegularExpressions

// Lowercase words separated by single spaces. The text read from an image is broken
// into lines and full of punctuation that nobody types in a search.
let normalize (text: string) =
    Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim()

let private words (text: string) =
    text.Split(' ', StringSplitOptions.RemoveEmptyEntries)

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

// Finds the items that contain every word of the query, also as part of a word. When
// there are none, one misread letter per word is allowed. The text of an item must be
// normalized already.
let search (textOf: 'a -> string) (query: string) (items: 'a list) =
    let contains (text: string) (term: string) = text.Contains(term, StringComparison.Ordinal)

    match words (normalize query) |> Array.toList with
    | [] -> items
    | terms ->
        match items |> List.filter (fun item -> List.forall (contains (textOf item)) terms) with
        | [] ->
            items
            |> List.filter (fun item ->
                let text = textOf item
                let textWords = lazy (words text)

                terms
                |> List.forall (fun term ->
                    contains text term
                    || (term.Length >= minFuzzyLength && textWords.Value |> Array.exists (isClose term))))
        | found -> found
