module comicviewer.Views

open System
open System.Globalization
open Giraffe.ViewEngine
open Catalog

let private timeZone = TimeZoneInfo.FindSystemTimeZoneById "Europe/Oslo"

let private formatDate (time: DateTimeOffset) =
    TimeZoneInfo.ConvertTime(time, timeZone).ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)

type Filter = { Comic: string; Query: string }

let feedUrl (filter: Filter) page =
    [ "comic", filter.Comic; "q", filter.Query; "page", (if page > 1 then string page else "") ]
    |> List.filter (fun (_, value) -> value <> "")
    |> List.map (fun (key, value) -> $"{key}={Uri.EscapeDataString value}")
    |> String.concat "&"
    |> fun query -> if query = "" then "/" else $"/?{query}"

let private layout pageTitle content =
    html [ _lang "en" ] [
        head [] [
            meta [ _charset "utf-8" ]
            meta [ _name "viewport"; _content "width=device-width, initial-scale=1" ]
            meta [ _name "color-scheme"; _content "light dark" ]
            // The content security policy allows neither inline styles nor eval.
            meta [ _name "htmx-config"; _content """{"includeIndicatorStyles":false,"allowEval":false}""" ]
            title [] [ str pageTitle ]
            link [ _rel "icon"; _href "/icon.svg"; _type "image/svg+xml" ]
            link [ _rel "stylesheet"; _href "/style.css" ]
            script [ _src "/htmx.min.js"; _defer ] []
        ]
        body [] content
    ]

let private images (strip: Strip) =
    let description =
        match (String.concat " " (strip.Text.Split([| '\n'; ' ' |], StringSplitOptions.RemoveEmptyEntries))) with
        | "" -> $"{strip.Comic} strip"
        | text -> $"{strip.Comic}: {text}"

    strip.Images
    |> List.mapi (fun index image ->
        // The text belongs to the whole strip, so only the first image carries it.
        img [ _src $"/image/{image.Id}"; _alt (if index = 0 then description else ""); attr "loading" "lazy" ])

let private captions (strip: Strip) =
    strip.Captions |> List.map (fun caption -> p [ _class "caption" ] [ str caption ])

let private card (strip: Strip) =
    article [] [
        header [] [
            h2 [] [ a [ _href (feedUrl { Comic = strip.Slug; Query = "" } 1) ] [ str strip.Comic ] ]
            a [ _class "date"; _href $"/strip/{strip.Id}" ] [ str (formatDate strip.PublishedAt) ]
        ]
        a [ _class "images"; _href $"/strip/{strip.Id}" ] (images strip)
        yield! captions strip
    ]

let private pageSize = 15

// One page of strips, ending in a link that htmx replaces with the next page when it
// comes into view. Without scripts it works as a plain link.
let strips filter page (found: Strip list) =
    let rest = found |> List.skip (min found.Length ((page - 1) * pageSize))

    [
        yield! rest |> List.truncate pageSize |> List.map card

        if rest.Length > pageSize then
            let next = feedUrl filter (page + 1)

            a [
                _class "more"
                _href next
                attr "hx-get" next
                attr "hx-trigger" "intersect once, click"
                attr "hx-swap" "outerHTML"
            ] [ str "Older comics" ]
    ]

// The part of the page that changes while searching.
let results filter page (found: Strip list) =
    [
        if filter.Query <> "" then
            let count = if found.Length = 1 then "1 strip" else $"{found.Length} strips"
            p [ _class "count"; attr "role" "status" ] [ str $"{count} matching “{filter.Query}”" ]
        elif List.isEmpty found then
            p [ _class "count" ] [ str "No comics here yet." ]

        yield! strips filter page found
    ]

let feed (catalog: Catalog) filter page found =
    layout "Comics" [
        header [ _class "top" ] [
            a [ _class "home"; _href "/" ] [ str "Comics" ]
            form [
                _action "/"
                attr "role" "search"
                attr "hx-get" "/"
                attr "hx-target" "#results"
                attr "hx-trigger" "input changed delay:300ms from:#q, change from:#comic, submit"
                attr "hx-push-url" "true"
                attr "hx-sync" "this:replace"
            ] [
                input [
                    _id "q"
                    _type "search"
                    _name "q"
                    _value filter.Query
                    _placeholder "Search comics"
                    attr "aria-label" "Search the text in comics"
                    _autocomplete "off"
                ]
                select [ _id "comic"; _name "comic"; attr "aria-label" "Comic" ] [
                    option [ _value "" ] [ str "All comics" ]
                    for slug, name in catalog.Comics do
                        option [ _value slug; if slug = filter.Comic then _selected ] [ str name ]
                ]
                noscript [] [ button [] [ str "Search" ] ]
            ]
        ]
        main [ _id "results" ] (results filter page found)
    ]

let strip (item: Strip) (older: Strip option) (newer: Strip option) =
    let link label (target: Strip option) =
        match target with
        | Some target -> a [ _href $"/strip/{target.Id}" ] [ str label ]
        | None -> span [] [ str label ]

    layout $"{item.Comic}, {formatDate item.PublishedAt}" [
        header [ _class "top" ] [
            a [ _class "home"; _href "/" ] [ str "Comics" ]
            nav [ attr "aria-label" item.Comic ] [ link "← Older" older; link "Newer →" newer ]
        ]
        main [] [
            article [ _class "single" ] [
                header [] [
                    h1 [] [ a [ _href (feedUrl { Comic = item.Slug; Query = "" } 1) ] [ str item.Comic ] ]
                    span [ _class "date" ] [ str (formatDate item.PublishedAt) ]
                ]
                div [ _class "images" ] (images item)
                yield! captions item
                if not (String.IsNullOrWhiteSpace item.Text) then
                    details [] [ summary [] [ str "Text in this comic" ]; p [ _class "text" ] [ str item.Text ] ]
            ]
        ]
    ]

let notFound =
    layout "Not found" [
        header [ _class "top" ] [ a [ _class "home"; _href "/" ] [ str "Comics" ] ]
        main [] [ p [ _class "count" ] [ str "That comic does not exist." ] ]
    ]
