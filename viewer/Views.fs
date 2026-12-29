module comicviewer.Views

open System
open System.Globalization
open Giraffe.ViewEngine
open Catalog

let private formatDate (day: DateOnly) =
    day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)

let private formatMonthName (month: DateOnly) =
    month.ToString("MMMM yyyy", CultureInfo.InvariantCulture)

type Filter = {
    Comic: string
    Query: string
    // Leaves out everything newer than this day.
    Until: DateOnly option
}

let private url path parameters =
    parameters
    |> List.filter (fun (_, value) -> value <> "")
    |> List.map (fun (key, value) -> $"{key}={Uri.EscapeDataString value}")
    |> String.concat "&"
    |> fun query -> if query = "" then path else $"{path}?{query}"

let feedUrl (filter: Filter) page =
    url "/" [
        "comic", filter.Comic
        "q", filter.Query
        "date", (filter.Until |> Option.map Calendar.formatDay |> Option.defaultValue "")
        "page", (if page > 1 then string page else "")
    ]

let private everything = { Comic = ""; Query = ""; Until = None }

let private calendarUrl comic month =
    url "/calendar" [ "month", Calendar.formatMonth month; "comic", comic ]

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

// The links to every part of the site, with the current one marked.
let private siteLinks current =
    nav [ _class "site"; attr "aria-label" "Comics" ] [
        for path, label in ("/", "Comics") :: ("/calendar", "Calendar") :: [ for series in Archive.series -> $"/archive/{series.Key}", series.Name ] do
            a [ _href path; if path = current then attr "aria-current" "page" ] [ str label ]
    ]

let private pagerLink label target =
    match target with
    | Some target -> a [ _href target ] [ str label ]
    | None -> span [] [ str label ]

// The text in an image on one line, for those who cannot see it.
let private describe name (text: string) =
    match String.concat " " (text.Split([| '\n'; ' ' |], StringSplitOptions.RemoveEmptyEntries)) with
    | "" -> $"{name} strip"
    | text -> $"{name}: {text}"

let private textDetails text =
    if String.IsNullOrWhiteSpace text then
        []
    else
        [ details [] [ summary [] [ str "Text in this comic" ]; p [ _class "text" ] [ str text ] ] ]

let private images (strip: Strip) =
    let description = describe strip.Comic strip.Text

    strip.Images
    |> List.mapi (fun index image ->
        // The text belongs to the whole strip, so only the first image carries it.
        img [ _src $"/image/{image.Id}"; _alt (if index = 0 then description else ""); attr "loading" "lazy" ])

let private captions (strip: Strip) =
    strip.Captions |> List.map (fun caption -> p [ _class "caption" ] [ str caption ])

let private card (strip: Strip) =
    article [] [
        header [] [
            h2 [] [ a [ _href (feedUrl { everything with Comic = strip.Slug } 1) ] [ str strip.Comic ] ]
            a [ _class "date"; _href $"/strip/{strip.Id}" ] [ str (formatDate strip.Day) ]
        ]
        a [ _class "images"; _href $"/strip/{strip.Id}" ] (images strip)
        yield! captions strip
    ]

let private pageSize = 15

// Replaced by htmx with the next page when it comes into view. Without scripts it works
// as a plain link.
let private moreLink next label =
    a [
        _class "more"
        _href next
        attr "hx-get" next
        attr "hx-trigger" "intersect once, click"
        attr "hx-swap" "outerHTML"
    ] [ str label ]

let private strips filter page (found: Strip list) =
    let rest = found |> List.skip (min found.Length ((page - 1) * pageSize))

    [
        yield! rest |> List.truncate pageSize |> List.map card

        if rest.Length > pageSize then
            moreLink (feedUrl filter (page + 1)) "Older comics"
    ]

let private isShown filter (strip: Strip) =
    filter.Until |> Option.forall (fun until -> strip.Day <= until)

let nextPage filter page (matching: Strip list) =
    matching |> List.filter (isShown filter) |> strips filter page

// The part of the page that changes while searching. Takes the matching strips of all
// dates, so that it can tell where the next newer ones are.
let results filter page (matching: Strip list) =
    let found, newerStrips = matching |> List.partition (isShown filter)

    [
        if filter.Query <> "" then
            let count = if found.Length = 1 then "1 strip" else $"{found.Length} strips"
            p [ _class "count"; attr "role" "status" ] [ str $"{count} matching “{filter.Query}”" ]

        match filter.Until with
        | Some until ->
            let newer = List.tryLast newerStrips

            p [ _class "count" ] [
                str $"Up to {formatDate until}. "

                match newer with
                | Some strip ->
                    a [ _href (feedUrl { filter with Until = Some strip.Day } 1) ] [ str "Next newer day" ]
                    str " · "
                | None -> ()

                a [ _href (feedUrl { filter with Until = None } 1) ] [ str "Newest" ]
            ]
        | None -> ()

        if List.isEmpty found && filter.Query = "" then
            p [ _class "count" ] [ str "No comics here." ]

        yield! strips filter page found
    ]

let private comicSelect (catalog: Catalog) selected =
    select [ _id "comic"; _name "comic"; attr "aria-label" "Comic" ] [
        option [ _value "" ] [ str "All comics" ]
        for slug, name in catalog.Comics do
            option [ _value slug; if slug = selected then _selected ] [ str name ]
    ]

let private searchButton label = noscript [] [ button [] [ str label ] ]

let feed (catalog: Catalog) filter page matching =
    layout "Comics" [
        header [ _class "top" ] [
            siteLinks "/"
            form [
                _action "/"
                attr "role" "search"
                attr "hx-get" "/"
                attr "hx-target" "#results"
                attr "hx-trigger" "input changed delay:300ms from:#q, change from:#comic, change from:#date, submit"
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
                comicSelect catalog filter.Comic
                input [
                    _id "date"
                    _type "date"
                    _name "date"
                    _value (filter.Until |> Option.map Calendar.formatDay |> Option.defaultValue "")
                    match catalog.Strips with
                    | [] -> ()
                    | strips ->
                        _min (Calendar.formatDay (List.last strips).Day)
                        _max (Calendar.formatDay (List.head strips).Day)
                    attr "aria-label" "Go back to date"
                    _title "Go back to date"
                ]
                searchButton "Search"
            ]
        ]
        main [ _id "results" ] (results filter page matching)
    ]

let strip (item: Strip) (older: Strip option) (newer: Strip option) =
    let link label (target: Strip option) =
        target |> Option.map (fun target -> $"/strip/{target.Id}") |> pagerLink label

    layout $"{item.Comic}, {formatDate item.Day}" [
        header [ _class "top" ] [
            siteLinks ""
            nav [ _class "pager"; attr "aria-label" item.Comic ] [ link "← Older" older; link "Newer →" newer ]
        ]
        main [] [
            article [ _class "single" ] [
                header [] [
                    h1 [] [ a [ _href (feedUrl { everything with Comic = item.Slug } 1) ] [ str item.Comic ] ]
                    a [ _class "date"; _href (feedUrl { everything with Until = Some item.Day } 1) ] [ str (formatDate item.Day) ]
                ]
                div [ _class "images" ] (images item)
                yield! captions item
                yield! textDetails item.Text
            ]
        ]
    ]

let private weekdays =
    [ "Monday"; "Tuesday"; "Wednesday"; "Thursday"; "Friday"; "Saturday"; "Sunday" ]

// Shows how many strips each day of a month has. A day opens the feed from there.
let calendar (catalog: Catalog) comic (month: DateOnly) (strips: Strip list) =
    let months = Calendar.months strips
    let older = months |> List.tryFind (fun other -> other < month)
    let newer = months |> List.tryFindBack (fun other -> other > month)
    let counts = strips |> List.countBy (fun strip -> strip.Day) |> Map.ofList

    let monthLink label target =
        target |> Option.map (calendarUrl comic) |> pagerLink label

    let cell day =
        match day with
        | None -> td [] []
        | Some(day: DateOnly) ->
            match Map.tryFind day counts with
            | None -> td [] [ span [ _class "day" ] [ str (string day.Day) ] ]
            | Some count ->
                let countText = if count = 1 then "1 strip" else $"{count} strips"

                td [] [
                    a [
                        _class "day"
                        _href (feedUrl { everything with Comic = comic; Until = Some day } 1)
                        attr "aria-label" $"{formatDate day}, {countText}"
                    ] [ str (string day.Day); small [] [ str (string count); span [ _class "unit" ] [ str (if count = 1 then " strip" else " strips") ] ] ]
                ]

    layout $"{formatMonthName month}, calendar" [
        header [ _class "top" ] [
            siteLinks "/calendar"
            nav [ _class "pager"; attr "aria-label" "Month" ] [ monthLink "← Older" older; monthLink "Newer →" newer ]
        ]
        main [] [
            section [ _id "calendar" ] [
                h1 [] [ str (formatMonthName month) ]
                form [
                    _action "/calendar"
                    attr "hx-get" "/calendar"
                    attr "hx-trigger" "change, submit"
                    attr "hx-target" "body"
                    attr "hx-push-url" "true"
                ] [
                    select [ _id "month"; _name "month"; attr "aria-label" "Month" ] [
                        // A month without strips can be opened by its address or by changing comic.
                        for other in List.distinct (month :: months) |> List.sortDescending do
                            option [ _value (Calendar.formatMonth other); if other = month then _selected ] [ str (formatMonthName other) ]
                    ]
                    comicSelect catalog comic
                    searchButton "Show"
                ]
                table [] [
                    thead [] [
                        tr [] [
                            for name in weekdays do
                                th [ attr "scope" "col"; attr "aria-label" name ] [ str (name.Substring(0, 3)) ]
                        ]
                    ]
                    tbody [] [ for week in Calendar.weeks month -> tr [] (List.map cell week) ]
                ]
            ]
        ]
    ]

let private archiveUrl (series: Archive.Series) query from =
    url $"/archive/{series.Key}" [ "q", query; "from", (if from > 1 then string from else "") ]

let private archiveImage (series: Archive.Series) (item: Archive.Item) =
    img [ _src $"/archive-image/{item.ObjectName}"; _alt (describe series.Name item.Text); attr "loading" "lazy" ]

// One page of an archive in reading order, starting at a number.
let archivePage (series: Archive.Series) query from (found: Archive.Item list) =
    let rest = found |> List.skipWhile (fun item -> item.Number < from)

    [
        for item in List.truncate pageSize rest do
            article [] [
                header [] [ a [ _class "date"; _href $"/archive/{series.Key}/{item.Number}" ] [ str $"No. {item.Number}" ] ]
                a [ _class "images"; _href $"/archive/{series.Key}/{item.Number}" ] [ archiveImage series item ]
            ]

        match List.tryItem pageSize rest with
        | Some next -> moreLink (archiveUrl series query next.Number) "More"
        | None -> ()
    ]

let archiveResults (series: Archive.Series) query from (found: Archive.Item list) =
    [
        if query <> "" then
            let shown = found |> List.filter (fun item -> item.Number >= from) |> List.length
            let count = if shown = 1 then "1 strip" else $"{shown} strips"
            let start = if from > 1 then $" from no. {from}" else ""
            p [ _class "count"; attr "role" "status" ] [ str $"{count} matching “{query}”{start}" ]
        elif List.isEmpty found then
            p [ _class "count" ] [ str "No comics here yet." ]

        yield! archivePage series query from found
    ]

let archive (series: Archive.Series) isComplete total query from found =
    layout series.Name [
        header [ _class "top" ] [
            siteLinks $"/archive/{series.Key}"
            form [
                _action $"/archive/{series.Key}"
                attr "role" "search"
                attr "hx-get" $"/archive/{series.Key}"
                attr "hx-target" "#results"
                attr "hx-trigger" "input changed delay:300ms from:#q, change from:#from, submit"
                attr "hx-push-url" "true"
                attr "hx-sync" "this:replace"
            ] [
                input [
                    _id "q"
                    _type "search"
                    _name "q"
                    _value query
                    _placeholder $"Search {series.Name}"
                    attr "aria-label" $"Search {series.Name}"
                    _autocomplete "off"
                ]
                input [
                    _id "from"
                    _type "number"
                    _name "from"
                    _min "1"
                    _max (string (max 1 total))
                    if from > 1 then _value (string from)
                    _placeholder $"No. 1–{total}"
                    attr "aria-label" "Start at number"
                ]
                searchButton "Search"
            ]
            a [ _href $"/archive/{series.Key}/random" ] [ str "Random" ]
        ]
        main [] [
            if not isComplete && total > 0 then
                p [ _class "count" ] [ str "The text of these comics is still being read, so searches may miss some." ]

            div [ _id "results" ] (archiveResults series query from found)
        ]
    ]

let archiveItem (series: Archive.Series) (item: Archive.Item) total =
    let link label number =
        (if number >= 1 && number <= total then Some $"/archive/{series.Key}/{number}" else None) |> pagerLink label

    layout $"{series.Name} no. {item.Number}" [
        header [ _class "top" ] [
            siteLinks ""
            nav [ _class "pager"; attr "aria-label" series.Name ] [
                link "← Previous" (item.Number - 1)
                a [ _href $"/archive/{series.Key}/random" ] [ str "Random" ]
                link "Next →" (item.Number + 1)
            ]
        ]
        main [] [
            article [ _class "single" ] [
                header [] [
                    h1 [] [ a [ _href (archiveUrl series "" item.Number) ] [ str series.Name ] ]
                    span [ _class "date" ] [ str $"No. {item.Number} of {total}" ]
                ]
                div [ _class "images" ] [ archiveImage series item ]
                yield! textDetails item.Text
            ]
        ]
    ]

let notFound =
    layout "Not found" [
        header [ _class "top" ] [ siteLinks "" ]
        main [] [ p [ _class "count" ] [ str "That comic does not exist." ] ]
    ]
