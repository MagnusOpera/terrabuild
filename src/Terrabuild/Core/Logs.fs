module Logs
open Cache
open System
open Humanizer

module Iconography =
    let restore_ok = Ansi.Emojis.popcorn
    let restore_ko = Ansi.Emojis.pretzel
    let build_ok = Ansi.Emojis.green_checkmark
    let build_ko = Ansi.Emojis.red_cross
    let task_status = Ansi.Emojis.eyes
    let task_pending = Ansi.Emojis.construction


type InsightsLinks = {
    Build: string
    Log: string -> string option -> string option
}

let dumpWithLinks (links: InsightsLinks option) (logId: Guid) (options: ConfigOptions.Options) (cache: ICache) (graph: GraphDef.Graph) (summary: Runner.Summary) =

    let stableRandomId (id: string) =
        $"{logId} {id}" |> Hash.md5 |> String.toLower

    let memberToBatch =
        graph.Batches
        |> Seq.collect (fun (KeyValue(batchId, members)) ->
            members |> Seq.map (fun nodeId -> nodeId, batchId))
        |> Map.ofSeq

    let reportId (nodeId: string) =
        memberToBatch |> Map.tryFind nodeId |> Option.defaultValue nodeId

    let isBatchReport (id: string) =
        graph.Batches |> Map.containsKey id

    let sortedNodes =
        summary.Nodes
        |> Seq.filter (fun (KeyValue(nodeId, _)) ->
            if graph.Batches |> Map.containsKey nodeId then false
            else summary.Nodes |> Map.containsKey nodeId)
        |> Seq.map (fun (KeyValue(nodeId, _)) -> graph.Nodes[nodeId])
        |> Seq.sortBy (fun node ->
            match summary.Nodes |> Map.tryFind node.Id with
            | Some nodeInfo ->
                match nodeInfo.Status with
                | Runner.TaskStatus.Success completionDate -> completionDate
                | Runner.TaskStatus.Failure (completionDate, _) -> completionDate
                | Runner.TaskStatus.Blocked (completionDate, _) -> completionDate
            | _ -> DateTime.MaxValue)
        |> List.ofSeq

    let buildBatchMemberLabel (projectDirs: string list) =
        let maxMembers = 5
        let members =
            projectDirs
            |> List.distinct
            |> List.sort
        let displayed = members |> List.truncate maxMembers
        let hiddenCount = members.Length - displayed.Length
        let displayedLabel =
            match displayed with
            | [] -> ""
            | _ -> displayed |> String.join " "
        if hiddenCount > 0 then
            $"{displayedLabel} ... +{hiddenCount}"
        else
            displayedLabel

    let buildTerminalLabel (id: string) (node: GraphDef.Node) (groupedNodes: GraphDef.Node list) =
        if isBatchReport id then
            let members =
                groupedNodes
                |> List.map (fun groupedNode -> groupedNode.ProjectDir)
                |> buildBatchMemberLabel
            $"{node.Target} {id} [{members}]"
        else
            $"{node.Target} {node.ProjectDir}"

    let buildBatchLabel (target: string) (batchId: string) =
        $"{target} batch {batchId}"

    let buildBatchHashLabel (target: string) (batchId: string) =
        $"{target} {batchId}"

    let getBatchProjectDirs (groupedNodes: GraphDef.Node list) =
        groupedNodes
        |> List.map (fun node -> node.ProjectDir)
        |> List.distinct
        |> List.sort

    let splitDurationEvenly (duration: TimeSpan) (parts: int) =
        if parts <= 0 then
            []
        else
            let totalTicks = duration.Ticks
            let baseTicks = totalTicks / int64 parts
            let remainder = totalTicks % int64 parts
            [ 0 .. parts - 1 ]
            |> List.map (fun index ->
                let extraTick = if int64 index < remainder then 1L else 0L
                TimeSpan(baseTicks + extraTick))


    let dumpMarkdown filename (nodes: GraphDef.Node seq) =
        let nodes = nodes |> List.ofSeq
        let originSummaries =
            nodes
            |> Seq.map (fun node ->
                let cacheEntryId = GraphDef.buildCacheKey node
                node.Id, cache.TryGetSummaryOnly false cacheEntryId)
            |> Map.ofSeq

        let reportGroups =
            nodes
            |> List.groupBy (fun node -> reportId node.Id)
            |> List.map (fun (id, groupNodes) ->
                let representative =
                    let sorted = groupNodes |> List.sortBy (fun n -> n.Id)
                    sorted
                    |> List.tryFind (fun node ->
                        match originSummaries |> Map.tryFind node.Id with
                        | Some (Some _) -> true
                        | _ -> false)
                    |> Option.defaultValue sorted.Head
                id, groupNodes, representative)

        let successful = summary.IsSuccess
        let existing = if IO.File.Exists filename then IO.FileInfo(filename).Length else 0L
        let budget = int (max 0L (1048576L - existing))
        let bytes (value: string) = Text.Encoding.UTF8.GetByteCount value
        let line value = value + Environment.NewLine
        let failed (node: GraphDef.Node) =
            match summary.Nodes[node.Id].Status with
            | Runner.TaskStatus.Failure _ -> true
            | _ -> false

        let statusEmoji (node: GraphDef.Node) =
            match summary.Nodes |> Map.tryFind node.Id with
            | Some nodeInfo ->
                match nodeInfo.Request, nodeInfo.Status with
                | Runner.TaskRequest.Restore, Runner.TaskStatus.Success _ -> Iconography.restore_ok
                | Runner.TaskRequest.Restore, Runner.TaskStatus.Failure _ -> Iconography.restore_ko
                | Runner.TaskRequest.Summary, Runner.TaskStatus.Success _ -> Iconography.restore_ok
                | Runner.TaskRequest.Summary, Runner.TaskStatus.Failure _ -> Iconography.restore_ko
                | Runner.TaskRequest.Exec, Runner.TaskStatus.Success _ -> Iconography.build_ok
                | Runner.TaskRequest.Exec, Runner.TaskStatus.Failure _ -> Iconography.build_ko
                | _, Runner.TaskStatus.Blocked _ -> Iconography.task_pending
            | _ -> Iconography.task_status

        let fenceFor (log: string) =
            let longest =
                Text.RegularExpressions.Regex.Matches(log, "`{3,}")
                |> Seq.fold (fun length m -> max length m.Length) 2
            String('`', longest + 1)

        let failureTails = System.Collections.Generic.Dictionary<string, string * string>()
        let excerpt id limit =
            match failureTails.TryGetValue id with
            | true, (header, path) when IO.File.Exists path ->
                let title = line header + line "Last output only. See the GitHub job log for the failed operation."
                let count = min 16384 (limit - bytes title - 32)
                if count <= 0 then None
                else
                    use stream = IO.File.OpenRead path
                    let buffer = Array.zeroCreate<byte> (int (min stream.Length (int64 count)))
                    stream.Seek(-int64 buffer.Length, IO.SeekOrigin.End) |> ignore
                    stream.ReadExactly buffer
                    // A byte window may start inside a UTF-8 code point.
                    let mutable start = 0
                    while start < buffer.Length && buffer[start] &&& 0xC0uy = 0x80uy do
                        start <- start + 1
                    let tail = Text.Encoding.UTF8.GetString(buffer, start, buffer.Length - start)
                    let firstBreak = tail.IndexOf('\n')
                    let tail =
                        if stream.Length > int64 buffer.Length && firstBreak >= 0 && firstBreak < tail.Length - 1 then
                            tail.Substring(firstBreak + 1)
                        else tail
                    let fence = fenceFor tail
                    let text = title + line fence + line tail + line fence
                    if bytes text <= limit then Some text else None
            | _ -> None

        let detail limit (reportId: string, groupedNodes: GraphDef.Node list, representative: GraphDef.Node) =
            let output = Text.StringBuilder()
            let mutable remaining = limit
            let append value =
                let text = line value
                remaining <- remaining - bytes text
                if remaining >= 0 then output.Append(text) |> ignore
            let header =
                let statusEmoji = statusEmoji representative
                let uniqueId = stableRandomId reportId
                let label =
                    if isBatchReport reportId then buildBatchHashLabel representative.Target reportId
                    else buildTerminalLabel reportId representative groupedNodes
                $"## <a name=\"user-content-{uniqueId}\"></a> {statusEmoji} {label}"

            header |> append
            if isBatchReport reportId then
                groupedNodes
                |> getBatchProjectDirs
                |> List.iter (fun projectDir -> $"- {projectDir}" |> append)
            let entry = GraphDef.buildCacheKey representative
            match cache.TryGetSummary (representative.CanReuseCache && not options.LocalOnly) entry with
            | None -> append "**No logs available**"
            | Some target ->
                for group in target.Operations do
                    for step in group do
                        if failed representative then failureTails[reportId] <- header, step.Log
                        append $"### {step.MetaCommand} (exit code {step.ExitCode} - {step.EndedAt})"
                        if options.Debug then
                            let cmd = $"{step.Command} {step.Arguments}" |> String.trim
                            append $"*{cmd}*"
                        if remaining >= 0 && IO.FileInfo(step.Log).Length <= int64 remaining then
                            let log = IO.readTextFile step.Log
                            let fence = fenceFor log
                            append fence
                            append log
                            append fence
                        else remaining <- -1
            if remaining < 0 then None else Some (output.ToString())

        let targets = options.Targets |> String.join " "
        let message, color =
            if successful then "success", "success"
            else "failure", "critical"
        let targetsBadge = options.Targets |> String.join "_"
        let summaryAnchor = stableRandomId "summary"
        let badge = $"[![{targets}](https://img.shields.io/badge/{targetsBadge}-build_{message}-{color})](#user-content-{summaryAnchor})"
        let heading = $"# <a name=\"user-content-{summaryAnchor}\"></a> Summary"
        let rows =
          reportGroups
          |> Seq.collect (fun (id, groupedNodes, representative) ->
              let originSummary = originSummaries[representative.Id]
              let duration =
                  match originSummary with
                  | Some (_, summary) -> summary.Duration
                  | _ -> TimeSpan.Zero

              if isBatchReport id then
                  let projectDirs = getBatchProjectDirs groupedNodes
                  let durations = splitDurationEvenly duration projectDirs.Length
                  Seq.zip projectDirs durations
                  |> Seq.map (fun (projectDir, projectDuration) ->
                      let label = $"{representative.Target} {projectDir}"
                      id, representative, label, projectDuration)
              else
                  Seq.singleton (id, representative, $"{representative.Target} {representative.ProjectDir}", duration))
          |> Seq.sortByDescending (fun (_, _, _, duration) -> duration)
          |> List.ofSeq
        let totals = Text.StringBuilder()
        let append value = totals.AppendLine(value: string) |> ignore
        let (cost, gain) =
            reportGroups
            |> List.fold (fun (cost, gain) (_, _, representative) ->
                let originSummary = originSummaries[representative.Id]
                match originSummary with
                | Some (origin, summary) ->
                    let duration = summary.Duration
                    if origin = Origin.Local then cost + duration, gain
                    else cost, gain + duration
                | _ -> cost, gain
            ) (TimeSpan.Zero, TimeSpan.Zero)
        $"| Total Cost | {cost.HumanizeAbbreviated()} |" |> append
        $"| Total Gain | {gain.HumanizeAbbreviated()} |" |> append
        if options.DryRun |> not then
            let duration = summary.EndedAt - options.StartedAt
            $"| Duration | {duration.HumanizeAbbreviated()} |" |> append

        let table = line "| Target | Duration |" + line "|--------|---------:|"
        let row node label (duration: TimeSpan) =
            line $"| {statusEmoji node} {label} | {duration.HumanizeAbbreviated()} |"
        let anchored id label = $"[{label}](#user-content-{stableRandomId id})"
        let details = System.Collections.Generic.Dictionary<string,string>()
        let mutable available = budget
        let addDetail ((id, _, _) as group) =
            match detail available group with
            | Some text ->
                details[id] <- text
                available <- available - bytes text
                true
            | None -> false
        let failures, others = reportGroups |> List.partition (fun (_, _, node) -> failed node)
        for group in failures do addDetail group |> ignore

        let fullReport () =
            let graph = { graph with Nodes = nodes |> Seq.map (fun node -> node.Id, node) |> Map.ofSeq }
            let origin (node: GraphDef.Node) = Some summary.Nodes[node.Id].Request
            let mermaid = Mermaid.render (Some statusEmoji) (Some origin) graph
            let header =
                line badge + line "<details><summary>Expand for details</summary>" + line "" + line heading + table
                + (rows |> List.map (fun (id,node,label,d) -> row node (anchored id label) d) |> String.concat "")
                + totals.ToString() + line "" + line "# Build Graph" + line "```mermaid"
                + (mermaid |> Seq.map line |> String.concat "") + line "```" + line "" + line "# Details"
            let footer = line "" + line "</details>" + line ""
            available <- available - bytes header - bytes footer
            if available >= 0 && details.Count = failures.Length && List.forall addDetail others then
                Some (header + (reportGroups |> List.map (fun (id,_,_) -> details[id]) |> String.concat "") + footer)
            else None

        let compact () =
            let count = if rows.Length = 1 then "1 target" else $"{rows.Length} targets"
            let intro = line $"### Build {message} · {count}" + line ""
            let description =
                match links with
                | Some urls -> line $"[View build in Insights]({urls.Build})" + line ""
                | None -> line "Report shortened to fit GitHub’s summary limit." + line ""
            let header = intro + description + table + totals.ToString()
            let note = line "" + line "Some targets or logs were omitted to fit GitHub’s summary limit."
            let mutable left = budget - bytes header - bytes note - bytes Environment.NewLine
            let mutable omitted = false
            // Reserve target rows and artifact links before spending space on inline text.
            let selected =
                rows
                |> List.sortBy (fun (_, node, _, _) -> not (failed node))
                |> List.choose (fun (id, node, label, duration) ->
                    let url = links |> Option.bind (fun urls ->
                        let production = summary.Nodes[node.Id].Provenance |> Option.map _.ProductionId
                        urls.Log (GraphDef.buildCacheKey node) production)
                    let suffix = url |> Option.map (fun uri -> $" · [View logs]({uri})") |> Option.defaultValue ""
                    let plain = row node (label + suffix) duration
                    if bytes plain > left then
                        omitted <- true
                        None
                    else
                        left <- left - bytes plain
                        Some (id, node, plain, row node (anchored id label + suffix) duration, url))
            let output = Text.StringBuilder(header)
            let logs = Text.StringBuilder()
            let rendered = System.Collections.Generic.HashSet<string>()
            for id, node, plain, linked, url in selected do
                let extra = bytes linked - bytes plain
                if failed node && not (rendered.Contains id) then
                    let inlineLog =
                        match details.TryGetValue id with
                        | true, text when bytes text + extra <= left -> Some text
                        | _ when url.IsNone -> excerpt id (left - extra)
                        | _ -> None
                    match inlineLog with
                    | Some text ->
                        left <- left - bytes text
                        logs.Append(text) |> ignore
                        rendered.Add(id) |> ignore
                    | None when url.IsNone -> omitted <- true
                    | None -> ()
                if rendered.Contains id && extra <= left then
                    left <- left - extra
                    output.Append(linked) |> ignore
                else
                    output.Append(plain) |> ignore
            if logs.Length > 0 then output.AppendLine().Append(logs) |> ignore
            if omitted then output.Append(note) |> ignore
            if bytes header + bytes note > budget then intro else output.ToString()

        let report =
            (if links.IsNone then fullReport () else None)
            |> Option.defaultWith compact
        if bytes report <= budget then IO.File.AppendAllText(filename, report)

    let dumpTerminal (nodes: GraphDef.Node seq) =
        let nodes = nodes |> List.ofSeq
        let reportGroups =
            nodes
            |> List.groupBy (fun node -> reportId node.Id)
            |> List.map (fun (id, groupNodes) ->
                let representative =
                    groupNodes
                    |> List.sortBy (fun n -> n.Id)
                    |> List.tryFind (fun node ->
                        let cacheEntryId = GraphDef.buildCacheKey node
                        cache.TryGetSummaryOnly false cacheEntryId |> Option.isSome)
                    |> Option.defaultValue (groupNodes |> List.minBy (fun n -> n.Id))
                id, groupNodes, representative)

        let dumpTerminal (id: string, groupedNodes: GraphDef.Node list, node: GraphDef.Node) =
            let label = buildTerminalLabel id node groupedNodes
            let formatEndedAt (value: System.DateTime) =
                value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)

            let getHeaderFooter success =
                let color =
                    if success then $"{Ansi.Styles.green}{Ansi.Emojis.checkmark}"
                    else $"{Ansi.Styles.red}{Ansi.Emojis.crossmark}"

                $"{color} {label}{Ansi.Styles.reset}", ""

            let (logStart, logEnd), dumpLogs =
                let cacheEntryId = GraphDef.buildCacheKey node
                let logSummary = cache.TryGetSummary (node.CanReuseCache && not options.LocalOnly) cacheEntryId
                match logSummary with
                | Some summary ->
                    let dumpLogs () =
                        summary.Operations |> Seq.iter (fun group ->
                            group |> Seq.iter (fun step ->
                                let endedAt = formatEndedAt step.EndedAt
                                $"{Ansi.Styles.yellow}{step.MetaCommand} {Ansi.Styles.dimwhite}(exit code {step.ExitCode} - {endedAt}){Ansi.Styles.reset}"
                                |> Terminal.writeLine
                                if options.Debug then
                                    $"{Ansi.Styles.cyan}{step.Command} {step.Arguments}{Ansi.Styles.reset}" |> Terminal.writeLine
                                step.Log |> IO.readTextFile |> Terminal.write
                            )
                        )

                    getHeaderFooter summary.IsSuccessful, dumpLogs
                | _ ->
                    let dumpNoLog() = $"{Ansi.Styles.yellow}No logs available{Ansi.Styles.reset}" |> Terminal.writeLine
                    getHeaderFooter false, dumpNoLog

            logStart |> Terminal.writeLine
            dumpLogs ()
            logEnd |> Terminal.writeLine

        reportGroups
        |> Seq.iter dumpTerminal


    let dumpGitHubActions (nodes: GraphDef.Node seq) =
        let nodes = nodes |> List.ofSeq
        let reportGroups =
            nodes
            |> List.groupBy (fun node -> reportId node.Id)
            |> List.map (fun (id, groupNodes) ->
                let representative =
                    groupNodes
                    |> List.sortBy (fun n -> n.Id)
                    |> List.tryFind (fun node ->
                        let cacheEntryId = GraphDef.buildCacheKey node
                        cache.TryGetSummaryOnly false cacheEntryId |> Option.isSome)
                    |> Option.defaultValue (groupNodes |> List.minBy (fun n -> n.Id))
                id, representative)

        let dumpTerminal (id: string, node: GraphDef.Node) =
            let label =
                if isBatchReport id then buildBatchLabel node.Target id
                else $"{node.Target} {node.ProjectDir}"
            let cacheEntryId = GraphDef.buildCacheKey node
            let summary = cache.TryGetSummaryOnly false cacheEntryId
            let formatEndedAt (value: System.DateTime) =
                value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)

            // Successful GitHub annotations need no operation logs.
            let failedSummary =
                summary
                |> Option.bind (fun (_, metadata) ->
                    if metadata.IsSuccessful then None
                    else cache.TryGetSummary (node.CanReuseCache && not options.LocalOnly) cacheEntryId)
            match failedSummary with
            | Some summary ->
                if summary.IsSuccessful |> not then
                    $"::error title=build failed::{label}" |> Terminal.writeLine
                    match summary.Operations |> List.tryLast with
                    | Some command ->
                        match command |> List.tryLast with
                        | Some operation ->
                            let endedAt = formatEndedAt operation.EndedAt
                            $"::group::{operation.MetaCommand} (exit code {operation.ExitCode} - {endedAt})"
                            |> Terminal.writeLine
                            operation.Log |> IO.readTextFile |> Terminal.write
                            $"::endgroup::" |> Terminal.writeLine
                        | _ -> ()
                    | _ -> ()
            | None -> ()

        reportGroups
        |> Seq.iter dumpTerminal


    let logger =
        let dump nodes logType =
            match logType with
            | Contracts.Markdown filename -> dumpMarkdown filename nodes
            | Contracts.Terminal -> dumpTerminal nodes
            | Contracts.GitHubActions -> dumpGitHubActions nodes
        fun nodes -> options.LogTypes |> List.iter (dump nodes)

    $"{Ansi.Emojis.eyes} Logs" |> Terminal.writeLine
    sortedNodes |> logger

let dumpLogs logId options cache graph summary =
    dumpWithLinks None logId options cache graph summary
