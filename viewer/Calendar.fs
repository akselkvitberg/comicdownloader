module comicviewer.Calendar

open System
open System.Globalization
open Catalog

// Always written the way date inputs and addresses do, whatever the server's culture.
let formatDay (day: DateOnly) = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
let formatMonth (month: DateOnly) = month.ToString("yyyy-MM", CultureInfo.InvariantCulture)

let private tryParse (format: string) (text: string) =
    match DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None) with
    | true, day -> Some day
    | _ -> None

let tryParseDay = tryParse "yyyy-MM-dd"
// The first day of the month.
let tryParseMonth = tryParse "yyyy-MM"

let monthOf (day: DateOnly) = DateOnly(day.Year, day.Month, 1)

// The months with strips in them, newest first.
let months (strips: Strip list) =
    strips |> List.map (fun strip -> monthOf strip.Day) |> List.distinct |> List.sortDescending

// The weeks of a month, Monday first. Days outside the month are None.
let weeks (month: DateOnly) =
    let blanks = (int month.DayOfWeek + 6) % 7
    let days = [ for day in 0 .. DateTime.DaysInMonth(month.Year, month.Month) - 1 -> Some(month.AddDays day) ]
    let cells = List.replicate blanks None @ days
    let padding = (7 - cells.Length % 7) % 7
    cells @ List.replicate padding None |> List.chunkBySize 7
