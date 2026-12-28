namespace GameTime.Reporting

open GameTime.Common
open System.Linq
open Giraffe.ViewEngine
open Giraffe.ViewEngine.Accessibility

/// A report that hasn't finished yet: its status ("new" or "pending") and how long ago it was submitted
type PendingReport = { Status: string; ElapsedSeconds: int }

module private Elapsed =
    /// Must match the formatting in report.js, which takes over ticking the time once the page loads
    let format (seconds: int) =
        if seconds < 60 then $"{seconds}s" else $"{seconds / 60}m {seconds % 60}s"

type ReportView() =
    static member Render(
        pathBase: string,
        antiforgeryFormField: string,
        antiforgeryToken: string,
        lastReportQuery: string,
        report: string seq seq,
        ?pending: PendingReport
    ) =
        BaseView.Render
            pathBase
            "Reports — GameTime"
            [
                form [_id "report-form"; _action $"{pathBase}/report"; _method "post"] [
                    textarea [_name "query"] [ str lastReportQuery ]
                    input [_type "hidden"; _name antiforgeryFormField; _value antiforgeryToken]
                    // A button rather than an input so Pico can draw its aria-busy spinner inside it
                    button [
                        _type "submit"
                        if pending.IsSome then
                            _ariaBusy "true"
                            _disabled
                    ] [ str (if pending.IsSome then "Running…" else "Run report") ]
                ]
                match pending with
                | Some pr ->
                    let label = if pr.Status = "new" then "Queued" else "Running"
                    article [ _id "report-pending"; attr "aria-live" "polite" ] [
                        p [ _ariaBusy "true" ] [
                            str $"{label} — "
                            span [ _id "report-elapsed"; _data "elapsed" (string pr.ElapsedSeconds) ] [
                                str (Elapsed.format pr.ElapsedSeconds)
                            ]
                        ]
                        small [] [ str "This page will reload by itself when the report finishes." ]
                    ]
                | None ->
                    if report.Count() > 0 then
                        table
                            []
                            (report
                            |> List.ofSeq
                            |> List.mapi (fun index row ->
                                let el = if index = 0 then th else td
                                let cells =
                                    row
                                    |> Seq.map (fun s -> el [] [ str s ])
                                    |> List.ofSeq
                                
                                tr [] cells))
                script [ _src $"{pathBase}/js/report.js" ] []
            ]
