module Terrabuild.Scripting

open System
open System.IO
open System.Diagnostics
open System.Threading
open System.Collections.Concurrent
open System.Collections.Generic
open Microsoft.FSharp.Reflection
open Terrabuild.ScriptingContracts
open Terrabuild.Expression
open Errors

let private withScriptErrors action =
    let fail area message (span: FScript.Language.Span) inner =
        let location =
            { File = span.Start.File
              StartLine = span.Start.Line
              StartColumn = span.Start.Column
              EndLine = span.End.Line
              EndColumn = span.End.Column }
        raise (TerrabuildException(message, area, inner, location))
    try action ()
    with
    | FScript.Language.ParseException error as ex -> fail ErrorArea.Parse error.Message error.Span ex
    | FScript.Language.TypeException error as ex -> fail ErrorArea.Type error.Message error.Span ex
    | FScript.Language.EvalException error as ex -> fail ErrorArea.Script error.Message error.Span ex
    | :? DivideByZeroException as ex -> raise (TerrabuildException(ex.Message, ErrorArea.Script, ex))

/// Match configuration values to the script's declared parameter types before invoking FScript.
module private FScriptArguments =
    open FScript.Language

    let rec adapt (typeDefs: Map<string, Type>) expected (value: Value) =
        let recurse t v = adapt typeDefs t v
        let adaptRecord expectedFields actualFields =
            let supplied =
                actualFields |> Map.map (fun name item ->
                    match Map.tryFind name expectedFields with
                    | Some fieldType -> recurse fieldType item
                    | None -> item)
            expectedFields |> Map.fold (fun fields name fieldType ->
                if Map.containsKey name fields then fields
                else
                    match fieldType with
                    | TOption _ -> Map.add name (VOption None) fields
                    | _ -> raiseTypeError $"Missing record argument field '{name}'") supplied
            |> VRecord
        match expected, value with
        | TNamed name, _ ->
            match typeDefs.TryFind name with
            | Some expanded -> recurse expanded value
            | None -> value
        | TOption _, VOption None -> value
        | TOption inner, VOption (Some item) -> VOption(Some(recurse inner item))
        | TOption inner, item -> VOption(Some(recurse inner item))
        | TList inner, VList items -> VList(List.map (recurse inner) items)
        | TTuple types, VTuple items when types.Length = items.Length -> VTuple(List.map2 recurse types items)
        | TRecord fields, VRecord actual
        | TRecordShape (_, fields, _), VRecord actual
            -> adaptRecord fields actual
        | TRecord fields, VMap actual
        | TRecordShape (_, fields, _), VMap actual
            ->
            actual
            |> Map.toList
            |> List.map (fun (key, item) ->
                match key with
                | MKString name -> name, item
                | _ -> raiseTypeError "Record arguments expect string map keys")
            |> Map.ofList
            |> adaptRecord fields
        | TMap (keyType, itemType), VMap items ->
            items |> Map.toList |> List.map (fun (key, item) ->
                let adaptedKey =
                    match key with
                    | MKString name ->
                        match recurse keyType (VString name) with
                        | VUnionCase (typeName, caseName, None) -> MKUnionCase(typeName, caseName)
                        | _ -> key
                    | _ -> key
                adaptedKey, recurse itemType item)
            |> Map.ofList |> VMap
        | TUnion (name, cases), VString caseName when cases.TryFind caseName = Some None ->
            VUnionCase(name, caseName, None)
        | TUnion (name, cases), VUnionCase (actualName, caseName, payload)
            when actualName = name || name.EndsWith("." + actualName, StringComparison.Ordinal) ->
            match cases.TryFind caseName, payload with
            | Some None, None -> VUnionCase(name, caseName, None)
            | Some (Some t), Some item -> VUnionCase(name, caseName, Some(recurse t item))
            | _ -> value
        | _ -> value

type private RuntimeInvoker = Terrabuild.Expression.Value -> System.Type -> objnull

type PerformanceSnapshot =
    { RuntimeInvokeCount: int64
      RuntimeInvokeDurationMs: float
      ScriptInvokeCount: int64
      ScriptInvokeDurationMs: float
      ToFScriptConversionCount: int64
      ToFScriptConversionDurationMs: float
      FromFScriptConversionCount: int64
      FromFScriptConversionDurationMs: float
      MethodResolutionCount: int64
      MethodResolutionDurationMs: float
      ScriptLoadCount: int64
      ScriptLoadDurationMs: float
      ScriptCacheHitCount: int64
      ScriptFunctionBreakdown: (string * int64 * float) list }

module private Performance =
    let mutable private runtimeInvokeCount = 0L
    let mutable private runtimeInvokeTicks = 0L
    let mutable private toFScriptCount = 0L
    let mutable private toFScriptTicks = 0L
    let mutable private fromFScriptCount = 0L
    let mutable private fromFScriptTicks = 0L
    let mutable private scriptInvokeCount = 0L
    let mutable private scriptInvokeTicks = 0L
    let mutable private methodResolutionCount = 0L
    let mutable private methodResolutionTicks = 0L
    let mutable private scriptLoadCount = 0L
    let mutable private scriptLoadTicks = 0L
    let mutable private scriptCacheHitCount = 0L
    let private scriptFunctionStats = ConcurrentDictionary<string, struct(int64 * int64)>()

    let inline private toMs (ticks: int64) =
        (float ticks * 1000.0) / float Stopwatch.Frequency

    let reset () =
        runtimeInvokeCount <- 0L
        runtimeInvokeTicks <- 0L
        toFScriptCount <- 0L
        toFScriptTicks <- 0L
        fromFScriptCount <- 0L
        fromFScriptTicks <- 0L
        scriptInvokeCount <- 0L
        scriptInvokeTicks <- 0L
        methodResolutionCount <- 0L
        methodResolutionTicks <- 0L
        scriptLoadCount <- 0L
        scriptLoadTicks <- 0L
        scriptCacheHitCount <- 0L
        scriptFunctionStats.Clear()

    let trackRuntimeInvoke (ticks: int64) =
        Interlocked.Increment(&runtimeInvokeCount) |> ignore
        Interlocked.Add(&runtimeInvokeTicks, ticks) |> ignore

    let trackToFScriptConversion (ticks: int64) =
        Interlocked.Increment(&toFScriptCount) |> ignore
        Interlocked.Add(&toFScriptTicks, ticks) |> ignore

    let trackFromFScriptConversion (ticks: int64) =
        Interlocked.Increment(&fromFScriptCount) |> ignore
        Interlocked.Add(&fromFScriptTicks, ticks) |> ignore

    let trackScriptInvoke (functionId: string) (ticks: int64) =
        Interlocked.Increment(&scriptInvokeCount) |> ignore
        Interlocked.Add(&scriptInvokeTicks, ticks) |> ignore
        scriptFunctionStats.AddOrUpdate(
            functionId,
            struct (1L, ticks),
            Func<_, _, _>(fun _ (struct (count, totalTicks)) -> struct (count + 1L, totalTicks + ticks)))
        |> ignore

    let trackMethodResolution (ticks: int64) =
        Interlocked.Increment(&methodResolutionCount) |> ignore
        Interlocked.Add(&methodResolutionTicks, ticks) |> ignore

    let trackScriptLoad (ticks: int64) =
        Interlocked.Increment(&scriptLoadCount) |> ignore
        Interlocked.Add(&scriptLoadTicks, ticks) |> ignore

    let trackScriptCacheHit () =
        Interlocked.Increment(&scriptCacheHitCount) |> ignore

    let snapshot () =
        let functionBreakdown =
            scriptFunctionStats
            |> Seq.map (fun pair ->
                let name = pair.Key
                let struct (count, ticks) = pair.Value
                name, count, toMs ticks)
            |> Seq.sortByDescending (fun (_, _, ms) -> ms)
            |> List.ofSeq

        { RuntimeInvokeCount = Interlocked.Read(&runtimeInvokeCount)
          RuntimeInvokeDurationMs = Interlocked.Read(&runtimeInvokeTicks) |> toMs
          ScriptInvokeCount = Interlocked.Read(&scriptInvokeCount)
          ScriptInvokeDurationMs = Interlocked.Read(&scriptInvokeTicks) |> toMs
          ToFScriptConversionCount = Interlocked.Read(&toFScriptCount)
          ToFScriptConversionDurationMs = Interlocked.Read(&toFScriptTicks) |> toMs
          FromFScriptConversionCount = Interlocked.Read(&fromFScriptCount)
          FromFScriptConversionDurationMs = Interlocked.Read(&fromFScriptTicks) |> toMs
          MethodResolutionCount = Interlocked.Read(&methodResolutionCount)
          MethodResolutionDurationMs = Interlocked.Read(&methodResolutionTicks) |> toMs
          ScriptLoadCount = Interlocked.Read(&scriptLoadCount)
          ScriptLoadDurationMs = Interlocked.Read(&scriptLoadTicks) |> toMs
          ScriptCacheHitCount = Interlocked.Read(&scriptCacheHitCount)
          ScriptFunctionBreakdown = functionBreakdown }

let resetPerformanceMetrics () = Performance.reset()
let getPerformanceSnapshot () = Performance.snapshot()

type Invocable private (runtimeInvoker: RuntimeInvoker) =
    member _.Invoke<'t>(value: Terrabuild.Expression.Value) =
        runtimeInvoker value typeof<'t> :?> 't

    static member internal FromRuntime(runtimeInvoke: RuntimeInvoker) =
        Invocable(runtimeInvoke)

type Script internal
    (
        scriptId: string,
        loaded: FScript.Runtime.ScriptHost.LoadedScript,
        exportedFunctions: Set<string>,
        descriptor: ScriptDescriptor,
        dispatchMethod: string option,
        defaultMethod: string option
    ) =
    let methodCache = ConcurrentDictionary<string, Invocable option>(StringComparer.Ordinal)
    let commandResolutionCache = ConcurrentDictionary<string, string option>(StringComparer.Ordinal)
    let mutable defaultResolutionCache: string option option = None

    member _.Identity = scriptId
    member val ProvenanceOrigin = "custom" with get, set
    member val ContractFingerprint = "" with get, set

    member _.GetMethod(name: string) =
        methodCache.GetOrAdd(
            name,
            Func<_, _>(fun methodName ->
                let startedAt = Stopwatch.GetTimestamp()
                let resolved =
                    if exportedFunctions |> Set.contains methodName then
                        let signature =
                            match loaded.ExportedFunctionSignatures |> Map.tryFind methodName with
                            | Some value -> value
                            | None -> raiseInvalidArg $"Missing signature metadata for exported function '{methodName}'"

                        let parameterPlan =
                            match signature.ParameterNames, signature.ParameterTypes with
                            | contextParam :: remainingParams, contextType :: remainingTypes ->
                                if contextParam <> "context" then
                                    raiseInvalidArg $"Exported function '{methodName}' must declare 'context' as first parameter"
                                contextType, List.zip remainingParams remainingTypes
                            | _ ->
                                raiseInvalidArg $"Exported function '{methodName}' must declare 'context' as first parameter"

                        let toFScriptArgument (parameterType: FScript.Language.Type) (value: Terrabuild.Expression.Value) =
                            Conversions.ToFScriptValue value
                            |> FScriptArguments.adapt loaded.TypeDefs parameterType

                        let runtimeInvoke (args: Terrabuild.Expression.Value) (targetType: System.Type) =
                            let invokeStartedAt = Stopwatch.GetTimestamp()
                            let inputMap =
                                match args with
                                | Terrabuild.Expression.Value.Map map -> map
                                | _ -> raiseTypeError $"FScript function '{methodName}' expects map-based arguments"

                            let contextType, remainingPlan = parameterPlan
                            let contextArg =
                                match inputMap |> Map.tryFind "context" with
                                | Some value -> toFScriptArgument contextType value
                                | None -> raiseTypeError $"Missing required argument 'context' for function '{methodName}'"

                            let remainingArgs =
                                remainingPlan
                                |> List.map (fun (parameterName, parameterType) ->
                                    match inputMap |> Map.tryFind parameterName with
                                    | Some value -> toFScriptArgument parameterType value
                                    | None ->
                                        match parameterType with
                                        | FScript.Language.TOption _ -> FScript.Language.VOption None
                                        | _ -> raiseTypeError $"Missing required argument '{parameterName}' for function '{methodName}'")

                            let scriptInvokeStartedAt = Stopwatch.GetTimestamp()
                            let result =
                                withScriptErrors (fun () -> FScript.Runtime.ScriptHost.invoke loaded methodName (contextArg :: remainingArgs))
                            Performance.trackScriptInvoke $"{scriptId}:{methodName}" (Stopwatch.GetTimestamp() - scriptInvokeStartedAt)
                            let mappedResult = Conversions.FromFScriptValue(targetType, result)
                            Performance.trackRuntimeInvoke(Stopwatch.GetTimestamp() - invokeStartedAt)
                            mappedResult

                        Invocable.FromRuntime(runtimeInvoke) |> Some
                    else
                        None
                Performance.trackMethodResolution(Stopwatch.GetTimestamp() - startedAt)
                resolved
            )
        )

    member _.ResolveCommandMethod(command: string) =
        commandResolutionCache.GetOrAdd(
            command,
            Func<_, _>(fun commandName ->
                if exportedFunctions |> Set.contains commandName then Some commandName
                else dispatchMethod
            )
        )

    member _.ResolveDefaultMethod() =
        match defaultResolutionCache with
        | Some methodName -> methodName
        | None ->
            let resolved = defaultMethod
            defaultResolutionCache <- Some resolved
            resolved

    member _.TryGetFunctionFlags(name: string) =
        if exportedFunctions |> Set.contains name then
            descriptor |> Map.tryFind name |> Option.defaultValue [] |> Some
        else
            None

and private Descriptor =
    static member Parse(exports: FScript.Language.ExportSignatures.ExportInfo list) : ScriptDescriptor =
        exports |> List.map (fun exported ->
            let fail detail =
                let position = exported.Span.Start
                let file = position.File |> Option.defaultValue "<script>"
                raiseInvalidArg $"{file}:{position.Line}:{position.Column}: Export '{exported.Name}': {detail}"
            if exported.Signature.IsNone then fail "Terrabuild exports must be functions"
            let decodeFlag = function
                | FScript.Language.VUnionCase("Protocol.ExportFlag", "Dispatch", None) -> ExportFlag.Dispatch
                | FScript.Language.VUnionCase("Protocol.ExportFlag", "Default", None) -> ExportFlag.Default
                | FScript.Language.VUnionCase("Protocol.ExportFlag", "Idempotent", None) -> ExportFlag.Idempotent
                | FScript.Language.VUnionCase("Protocol.ExportFlag", "Cache", Some(FScript.Language.VUnionCase("Protocol.Cacheability", policy, None))) ->
                    match policy with
                    | "Never" -> ExportFlag.Cache Cacheability.Never
                    | "Local" -> ExportFlag.Cache Cacheability.Local
                    | "External" -> ExportFlag.Cache Cacheability.External
                    | "Remote" -> ExportFlag.Cache Cacheability.Remote
                    | _ -> fail "Unknown cache policy"
                | _ -> fail "Expected Protocol.ExportFlag values"
            let flags =
                match exported.Metadata with
                | None -> []
                | Some(FScript.Language.VList values) -> List.map decodeFlag values
                | _ -> fail "Expected a list of Protocol.ExportFlag values"
            if flags |> List.distinct |> List.length <> flags.Length then fail "Duplicate export flags"
            let cachePolicies = flags |> List.choose (function ExportFlag.Cache policy -> Some policy | _ -> None)
            if cachePolicies.Length > 1 then fail "Only one cache policy is allowed"
            exported.Name, flags)
        |> Map.ofList

    static member ResolveDispatchAndDefault(descriptor: ScriptDescriptor) =
        let dispatchMethods =
            descriptor
            |> Map.toList
            |> List.choose (fun (name, flags) -> if flags |> List.contains ExportFlag.Dispatch then Some name else None)

        let defaultMethods =
            descriptor
            |> Map.toList
            |> List.choose (fun (name, flags) -> if flags |> List.contains ExportFlag.Default then Some name else None)

        match dispatchMethods with
        | _ :: _ :: _ -> raiseInvalidArg "Only one function can be flagged as Dispatch"
        | _ -> ()

        match defaultMethods with
        | _ :: _ :: _ -> raiseInvalidArg "Only one function can be flagged as Default"
        | _ -> ()

        dispatchMethods |> List.tryHead, defaultMethods |> List.tryHead

and private Conversions =
    static let objectConverters = ConcurrentDictionary<System.Type, objnull -> FScript.Language.Value>()
    static let returnDecoders = ConcurrentDictionary<System.Type, FScript.Language.Value -> objnull>()

    static member private toFScriptCoreValue(value: Terrabuild.Expression.Value) =
        let rec convert value =
            match value with
            | Terrabuild.Expression.Value.Nothing -> FScript.Language.VOption None
            | Terrabuild.Expression.Value.Bool boolValue -> FScript.Language.VBool boolValue
            | Terrabuild.Expression.Value.String stringValue -> FScript.Language.VString stringValue
            | Terrabuild.Expression.Value.Number numberValue -> FScript.Language.VInt (int64 numberValue)
            | Terrabuild.Expression.Value.Enum enumValue -> FScript.Language.VString enumValue
            | Terrabuild.Expression.Value.Map mapValue ->
                mapValue
                |> Map.toList
                |> List.map (fun (key, itemValue) -> FScript.Language.MKString key, convert itemValue)
                |> Map.ofList
                |> FScript.Language.VMap
            | Terrabuild.Expression.Value.List listValue -> listValue |> List.map convert |> FScript.Language.VList
            | Terrabuild.Expression.Value.Object objectValue -> Conversions.toFScriptValueFromObject objectValue
        convert value

    static member private buildObjectConverter(valueType: System.Type) =
        if valueType = typeof<string> then
            fun (objValue: objnull) ->
                match objValue with
                | :? string as str -> FScript.Language.VString str
                | _ -> raiseTypeError "Expected string object value"
        elif valueType = typeof<bool> then
            fun (objValue: objnull) -> FScript.Language.VBool (objValue :?> bool)
        elif valueType = typeof<int> then
            fun (objValue: objnull) -> FScript.Language.VInt (int64 (objValue :?> int))
        elif valueType = typeof<int64> then
            fun (objValue: objnull) -> FScript.Language.VInt (objValue :?> int64)
        elif valueType = typeof<float> then
            fun (objValue: objnull) -> FScript.Language.VFloat (objValue :?> float)
        elif valueType = typeof<double> then
            fun (objValue: objnull) -> FScript.Language.VFloat (objValue :?> double)
        elif FSharpType.IsRecord(valueType, true) then
            let fields = FSharpType.GetRecordFields(valueType)
            let fieldConverters = fields |> Array.map (fun fieldInfo -> fieldInfo.Name, Conversions.getObjectConverter fieldInfo.PropertyType)
            fun (objValue: objnull) ->
                let values = FSharpValue.GetRecordFields(nonNull objValue)
                let mapped =
                    Array.zip fieldConverters values
                    |> Array.map (fun ((fieldName, fieldConverter), fieldValue) -> fieldName, fieldConverter fieldValue)
                    |> Map.ofArray
                FScript.Language.VRecord mapped
        elif FSharpType.IsUnion(valueType, true) && valueType.IsGenericType && valueType.GetGenericTypeDefinition() = typedefof<option<_>> then
            let valueConverter = valueType.GetGenericArguments()[0] |> Conversions.getObjectConverter
            fun (objValue: objnull) ->
                if isNull objValue then
                    FScript.Language.VOption None
                else
                    let unionCase, fields = FSharpValue.GetUnionFields(nonNull objValue, valueType)
                    match unionCase.Name, fields with
                    | "None", _ -> FScript.Language.VOption None
                    | "Some", [| item |] -> FScript.Language.VOption (Some (valueConverter item))
                    | _ -> raiseTypeError $"Unsupported option value '{unionCase.Name}'"
        elif FSharpType.IsUnion(valueType, true)
             && (not valueType.IsGenericType || valueType.GetGenericTypeDefinition() <> typedefof<list<_>>) then
            let unionCases = FSharpType.GetUnionCases(valueType)
            if unionCases |> Array.exists (fun unionCase -> unionCase.GetFields().Length <> 0) then
                raiseTypeError $"Unsupported script argument type '{valueType.FullName}'"
            fun (objValue: objnull) ->
                let unionCase, fields = FSharpValue.GetUnionFields(nonNull objValue, valueType)
                match fields with
                | [| |] -> FScript.Language.VUnionCase(valueType.Name, unionCase.Name, None)
                | _ -> raiseTypeError $"Unsupported union value '{unionCase.Name}'"
        elif valueType.IsGenericType && valueType.GetGenericTypeDefinition() = typedefof<list<_>> then
            let elementConverter = valueType.GetGenericArguments()[0] |> Conversions.getObjectConverter
            fun (objValue: objnull) ->
                let items =
                    match objValue with
                    | :? System.Collections.IEnumerable as enumerable ->
                        enumerable
                        |> Seq.cast<obj>
                        |> Seq.map elementConverter
                        |> Seq.toList
                    | _ -> raiseTypeError $"Unsupported list source type '{valueType.FullName}'"
                FScript.Language.VList items
        elif valueType.IsGenericType && valueType.GetGenericTypeDefinition() = typedefof<Set<_>> then
            let elementConverter = valueType.GetGenericArguments()[0] |> Conversions.getObjectConverter
            fun (objValue: objnull) ->
                let items =
                    match objValue with
                    | :? System.Collections.IEnumerable as enumerable ->
                        enumerable
                        |> Seq.cast<obj>
                        |> Seq.map elementConverter
                        |> Seq.toList
                    | _ -> raiseTypeError $"Unsupported set source type '{valueType.FullName}'"
                FScript.Language.VList items
        else
            raiseTypeError $"Unsupported object parameter type '{valueType.FullName}'"

    static member private getObjectConverter(valueType: System.Type) =
        objectConverters.GetOrAdd(valueType, Func<_, _>(fun currentType -> Conversions.buildObjectConverter currentType))

    static member private toFScriptValueFromObject (value: objnull) =
        if isNull value then
            FScript.Language.VOption None
        else
            let converter = value.GetType() |> Conversions.getObjectConverter
            converter value

    static member ToFScriptValue(value: Terrabuild.Expression.Value) =
        let startedAt = Stopwatch.GetTimestamp()
        let converted = Conversions.toFScriptCoreValue value
        Performance.trackToFScriptConversion(Stopwatch.GetTimestamp() - startedAt)
        converted

    static member private toTerrabuildValue(value: FScript.Language.Value) =
        let rec convert (currentValue: FScript.Language.Value) =
            match currentValue with
            | FScript.Language.VUnit -> Terrabuild.Expression.Value.Nothing
            | FScript.Language.VBool boolValue -> Terrabuild.Expression.Value.Bool boolValue
            | FScript.Language.VInt intValue -> Terrabuild.Expression.Value.Number (int intValue)
            | FScript.Language.VString stringValue -> Terrabuild.Expression.Value.String stringValue
            | FScript.Language.VList listValue -> listValue |> List.map convert |> Terrabuild.Expression.Value.List
            | FScript.Language.VRecord mapValue -> mapValue |> Map.map (fun _ itemValue -> convert itemValue) |> Terrabuild.Expression.Value.Map
            | FScript.Language.VMap mapValue ->
                mapValue
                |> Map.toList
                |> List.map (fun (key, itemValue) ->
                    match key with
                    | FScript.Language.MKString name -> name, convert itemValue
                    | _ -> raiseTypeError "Terrabuild map values expect string keys")
                |> Map.ofList
                |> Terrabuild.Expression.Value.Map
            | FScript.Language.VOption None -> Terrabuild.Expression.Value.Nothing
            | FScript.Language.VOption (Some optionValue) -> convert optionValue
            | _ -> raiseTypeError $"Unsupported FScript value '{currentValue}' for Terrabuild.Expression.Value"
        convert value

    static member private buildFScriptDecoder(targetType: System.Type) =
        if targetType = typeof<string> then
            fun value ->
                match value with
                | FScript.Language.VString stringValue -> box stringValue
                | _ -> raiseTypeError $"Expected string return type, got {value}"
        elif targetType = typeof<int> then
            fun value ->
                match value with
                | FScript.Language.VInt intValue -> box (int intValue)
                | _ -> raiseTypeError $"Expected int return type, got {value}"
        elif targetType = typeof<bool> then
            fun value ->
                match value with
                | FScript.Language.VBool boolValue -> box boolValue
                | _ -> raiseTypeError $"Expected bool return type, got {value}"
        elif targetType = typeof<float> || targetType = typeof<double> then
            fun value ->
                match value with
                | FScript.Language.VFloat floatValue -> box floatValue
                | _ -> raiseTypeError $"Expected float return type, got {value}"
        elif targetType.IsGenericType && targetType.GetGenericTypeDefinition() = typedefof<option<_>> then
            let innerType = targetType.GetGenericArguments()[0]
            let innerDecoder = Conversions.getFScriptDecoder innerType
            let unionCases = FSharpType.GetUnionCases(targetType)
            let noneCase = unionCases |> Array.find (fun unionCase -> unionCase.Name = "None")
            let someCase = unionCases |> Array.find (fun unionCase -> unionCase.Name = "Some")
            fun value ->
                match value with
                | FScript.Language.VOption None -> FSharpValue.MakeUnion(noneCase, [| |])
                | FScript.Language.VOption (Some item) -> FSharpValue.MakeUnion(someCase, [| innerDecoder item |])
                | _ -> raiseTypeError $"Expected option return type, got {value}"
        elif targetType.IsGenericType && targetType.GetGenericTypeDefinition() = typedefof<list<_>> then
            let innerType = targetType.GetGenericArguments()[0]
            let innerDecoder = Conversions.getFScriptDecoder innerType
            let unionCases = FSharpType.GetUnionCases(targetType)
            let nilCase = unionCases |> Array.find (fun unionCase -> unionCase.Name = "Empty")
            let consCase = unionCases |> Array.find (fun unionCase -> unionCase.Name = "Cons")
            let empty = FSharpValue.MakeUnion(nilCase, [| |])
            fun value ->
                match value with
                | FScript.Language.VList items ->
                    items
                    |> List.map innerDecoder
                    |> List.rev
                    |> List.fold (fun state item -> FSharpValue.MakeUnion(consCase, [| item; state |])) empty
                | _ -> raiseTypeError $"Expected list return type, got {value}"
        elif targetType.IsGenericType && targetType.GetGenericTypeDefinition() = typedefof<Set<_>> then
            let innerType = targetType.GetGenericArguments()[0]
            let innerDecoder = Conversions.getFScriptDecoder innerType
            let setModuleType =
                match typeof<Set<string>>.Assembly.GetType("Microsoft.FSharp.Collections.SetModule") with
                | null -> raiseBugError "Cannot resolve FSharp SetModule type"
                | value -> value
            let ofSeqMethod = setModuleType.GetMethods() |> Array.find (fun methodInfo -> methodInfo.Name = "OfSeq")
            let genericOfSeq = ofSeqMethod.MakeGenericMethod([| innerType |])
            fun value ->
                let values: obj =
                    match value with
                    | FScript.Language.VList items ->
                        let array = System.Array.CreateInstance(innerType, items.Length)
                        items |> List.iteri (fun index item -> array.SetValue(innerDecoder item, index))
                        array
                    | _ -> raiseTypeError $"Expected list return type to decode set, got {value}"
                genericOfSeq.Invoke(null, [| values |])
        elif targetType = typeof<Terrabuild.Expression.Value> then
            fun value -> box (Conversions.toTerrabuildValue value)
        elif FSharpType.IsUnion(targetType, true) then
            let unionCases = FSharpType.GetUnionCases(targetType)
            if unionCases |> Array.exists (fun unionCase -> unionCase.GetFields().Length <> 0) then
                raiseTypeError $"Unsupported script return type '{targetType.FullName}'"
            fun value ->
                match value with
                | FScript.Language.VUnionCase(_, caseName, None) ->
                    let unionCase =
                        unionCases
                        |> Array.tryFind (fun item -> String.Equals(item.Name, caseName, StringComparison.OrdinalIgnoreCase))
                        |> Option.defaultWith (fun () -> raiseTypeError $"Unknown union case '{caseName}' for '{targetType.FullName}'")
                    FSharpValue.MakeUnion(unionCase, [| |])
                | FScript.Language.VString caseName ->
                    let unionCase =
                        unionCases
                        |> Array.tryFind (fun item -> String.Equals(item.Name, caseName, StringComparison.OrdinalIgnoreCase))
                        |> Option.defaultWith (fun () -> raiseTypeError $"Unknown union case '{caseName}' for '{targetType.FullName}'")
                    FSharpValue.MakeUnion(unionCase, [| |])
                | _ -> raiseTypeError $"Expected union return type, got {value}"
        elif FSharpType.IsRecord(targetType, true) then
            let fields = FSharpType.GetRecordFields(targetType)
            let fieldDecoders =
                fields
                |> Array.map (fun fieldInfo ->
                    let isOptional =
                        fieldInfo.PropertyType.IsGenericType
                        && fieldInfo.PropertyType.GetGenericTypeDefinition() = typedefof<option<_>>
                    fieldInfo.Name, Conversions.getFScriptDecoder fieldInfo.PropertyType, isOptional)
            fun value ->
                let sourceMap =
                    match value with
                    | FScript.Language.VRecord map -> map
                    | FScript.Language.VMap map ->
                        map
                        |> Map.toList
                        |> List.map (fun (key, itemValue) ->
                            match key with
                            | FScript.Language.MKString name -> name, itemValue
                            | _ -> raiseTypeError "Record decoding expects string map keys")
                        |> Map.ofList
                    | _ -> raiseTypeError $"Expected record return type, got {value}"
                let fieldValues =
                    fieldDecoders
                    |> Array.map (fun (fieldName, fieldDecoder, isOptional) ->
                        match sourceMap |> Map.tryFind fieldName with
                        | Some fieldValue -> fieldDecoder fieldValue
                        | None when isOptional -> fieldDecoder (FScript.Language.VOption None)
                        | None -> raiseTypeError $"Missing field '{fieldName}' in script result")
                FSharpValue.MakeRecord(targetType, fieldValues)
        else
            raiseTypeError $"Unsupported script return type '{targetType.FullName}'"

    static member private getFScriptDecoder(targetType: System.Type) =
        returnDecoders.GetOrAdd(targetType, Func<_, _>(fun currentType -> Conversions.buildFScriptDecoder currentType))

    static member FromFScriptValue(targetType: System.Type, value: FScript.Language.Value) =
        let startedAt = Stopwatch.GetTimestamp()
        let decoded = (Conversions.getFScriptDecoder targetType) value
        Performance.trackFromFScriptConversion(Stopwatch.GetTimestamp() - startedAt)
        decoded

let private cache = ConcurrentDictionary<string, Lazy<Script>>(StringComparer.Ordinal)

let private removeCacheEntry cacheKey (entry: Lazy<Script>) =
    (cache :> ICollection<KeyValuePair<string, Lazy<Script>>>).Remove(KeyValuePair(cacheKey, entry))
    |> ignore

let rec private loadCachedScript cacheKey load =
    let candidate =
        Lazy<Script>(
            (fun () ->
                let startedAt = Stopwatch.GetTimestamp()
                let script = withScriptErrors load
                Performance.trackScriptLoad(Stopwatch.GetTimestamp() - startedAt)
                script),
            LazyThreadSafetyMode.ExecutionAndPublication)

    let entry = cache.GetOrAdd(cacheKey, candidate)
    let isCacheHit = not (obj.ReferenceEquals(entry, candidate))

    try
        let script = entry.Value
        if isCacheHit then
            Performance.trackScriptCacheHit()
        script
    with _ ->
        removeCacheEntry cacheKey entry
        if isCacheHit then
            loadCachedScript cacheKey load
        else
            reraise ()

let private toFScriptScript (scriptIdentity: string) (loaded: FScript.Runtime.ScriptHost.LoadedScript) =
    loaded.ExportedFunctionNames
    |> List.iter (fun functionName ->
        match loaded.ExportedFunctionSignatures |> Map.tryFind functionName with
        | Some signature ->
            match signature.ParameterNames with
            | "context" :: _ -> ()
            | _ -> raiseInvalidArg $"Exported function '{functionName}' must declare 'context' as first parameter"
        | None ->
            raiseInvalidArg $"Missing signature metadata for exported function '{functionName}'")
    let descriptor = Descriptor.Parse loaded.Exports
    let dispatchMethod, defaultMethod = Descriptor.ResolveDispatchAndDefault descriptor
    let exportedFunctions = loaded.ExportedFunctionNames |> Set.ofList
    Script(scriptIdentity, loaded, exportedFunctions, descriptor, dispatchMethod, defaultMethod)

let private toFScriptStringLiteral (value: string) =
    let escaped =
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
    $"\"{escaped}\""

let private prependEnvironmentBinding (scriptName: string option) (arguments: string list) (source: string) =
    let scriptNameLiteral =
        match scriptName with
        | Some value -> $"Some {toFScriptStringLiteral value}"
        | None -> "None"

    let argumentsLiteral =
        match arguments with
        | [] -> "[]"
        | values ->
            values
            |> List.map toFScriptStringLiteral
            |> String.concat "; "
            |> sprintf "[%s]"

    let prelude =
        String.concat
            "\n"
            [ "let asEnvironment (value: Environment) = value"
              $"let Env = asEnvironment {{ ScriptName = {scriptNameLiteral}; Arguments = {argumentsLiteral} }}"
              "" ]

    let newline =
        if source.Contains("\r\n", StringComparison.Ordinal) then "\r\n"
        else "\n"

    let lines =
        source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')

    let isCommentOrBlank (line: string) =
        let trimmed = line.Trim()
        String.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal)

    let isImport (line: string) =
        line.TrimStart().StartsWith("import ", StringComparison.Ordinal)

    let mutable index = 0
    let mutable seenImport = false
    let mutable keepScanning = true

    while index < lines.Length && keepScanning do
        let line = lines[index]
        if isImport line then
            seenImport <- true
            index <- index + 1
        elif isCommentOrBlank line then
            index <- index + 1
        else
            keepScanning <- false

    let insertionIndex = if seenImport then index else 0
    let before = lines |> Array.take insertionIndex |> String.concat newline
    let after = lines |> Array.skip insertionIndex |> String.concat newline

    if insertionIndex = 0 then
        prelude + source
    elif String.IsNullOrEmpty(after) then
        before + newline + prelude
    else
        before + newline + prelude + after

let private normalizeDeniedPathGlobs (deniedPathGlobs: string list) =
    deniedPathGlobs
    |> List.map (fun glob -> glob.Trim().Replace("\\", "/", StringComparison.Ordinal))
    |> List.filter (String.IsNullOrWhiteSpace >> not)
    |> List.distinct

let private deniedPathGlobsCacheToken (deniedPathGlobs: string list) =
    deniedPathGlobs
    |> normalizeDeniedPathGlobs
    |> List.sort
    |> String.concat "|"

// Interpreter adaptation belongs to embedding; protocol authoring uses only the SDK.
let private createFScriptRegistration (context: FScript.Runtime.HostContext) =
    let runtime = FScript.Runtime.Registry.registration context
    let protocol =
        FScriptProtocol.registration (FScript.Extensibility.HostContext(context.RootDirectory, context.DeniedPathGlobs, []))
        |> FScript.Runtime.ExtensionBridge.toLanguageRegistrationWithPermissions context.Permissions
    // Preserve native generic intrinsics such as Json.deserialize. The SDK bridge
    // exposes their type tokens explicitly for providers and is not a round trip.
    { protocol with
        Functions = runtime.Functions @ protocol.Functions
        Types = runtime.Types @ protocol.Types
        Unions = runtime.Unions @ protocol.Unions }

let private createFScriptHostContext (rootDirectory: string) (deniedPathGlobs: string list) =
    let fullRoot = Path.GetFullPath(rootDirectory)
    let deniedPathGlobs = normalizeDeniedPathGlobs deniedPathGlobs
    let context: FScript.Runtime.HostContext =
        { Permissions = FScript.Language.HostPermissions.IO ||| FScript.Language.HostPermissions.Threading
          RootDirectory = fullRoot
          DeniedPathGlobs = deniedPathGlobs }
    context

/// Inspects and validates the extension contract without executing script code.
let private inspectProgram rootDirectory program =
    let registration = createFScriptRegistration (createFScriptHostContext rootDirectory [])
    let exports = FScript.Runtime.ScriptHost.inspectProgramWithRegistration registration program
    let descriptor = Descriptor.Parse exports
    Descriptor.ResolveDispatchAndDefault descriptor |> ignore
    exports, descriptor

let inspectScriptSource rootDirectory source =
    FScript.Language.FScript.parse source |> inspectProgram rootDirectory

let inspectScriptFile rootDirectory scriptFile =
    FScript.Language.FScript.parseFileWithIncludes rootDirectory scriptFile |> inspectProgram rootDirectory

let private loadFScript (rootDirectory: string) (deniedPathGlobs: string list) (scriptFile: string) =

    let fullPath = Path.GetFullPath(scriptFile)
    let registration = createFScriptRegistration (createFScriptHostContext rootDirectory deniedPathGlobs)
    let scriptName = Some (Path.GetFileName(fullPath))
    let entrySource = File.ReadAllText(fullPath) |> prependEnvironmentBinding scriptName []
    let loaded =
        FScript.Runtime.ScriptHost.loadSourceWithIncludesAndRegistration
            registration
            rootDirectory
            fullPath
            entrySource
            (fun resolvedPath -> File.ReadAllText(resolvedPath) |> Some)
    let scriptIdentity = Path.GetRelativePath(rootDirectory, fullPath).Replace('\\', '/')
    toFScriptScript $"file:{scriptIdentity}" loaded

let private loadFScriptFromSourceWithIncludes
    (scriptIdentity: string)
    (hostRootDirectory: string)
    (deniedPathGlobs: string list)
    (includeRootDirectory: string)
    (entryFile: string)
    (entrySource: string)
    (resolveImportedSource: string -> string option) =
    let registration = createFScriptRegistration (createFScriptHostContext hostRootDirectory deniedPathGlobs)
    let scriptName = Some (Path.GetFileName(entryFile))
    let entrySource = entrySource |> prependEnvironmentBinding scriptName []
    let loaded =
        FScript.Runtime.ScriptHost.loadSourceWithIncludesAndRegistration
            registration
            includeRootDirectory
            entryFile
            entrySource
            resolveImportedSource
    toFScriptScript scriptIdentity loaded

let loadScriptWithDeniedPathGlobs (rootDirectory: string) (_references: string list) (deniedPathGlobs: string list) (scriptFile: string) =
    let fullScriptPath = Path.GetFullPath(scriptFile)
    let fullRootDirectory = Path.GetFullPath(rootDirectory)
    let deniedToken = deniedPathGlobs |> deniedPathGlobsCacheToken
    let cacheKey = $"{fullRootDirectory}::{deniedToken}::{fullScriptPath}"
    loadCachedScript cacheKey (fun () ->
        let extension = Path.GetExtension(fullScriptPath).ToLowerInvariant()

        if extension <> ".fss" then
            raiseInvalidArg $"Legacy F# extension scripts are no longer supported; migrate '{scriptFile}' to '.fss'"

        loadFScript fullRootDirectory deniedPathGlobs fullScriptPath)

let loadScript (rootDirectory: string) (references: string list) (scriptFile: string) =
    loadScriptWithDeniedPathGlobs rootDirectory references [ ".git" ] scriptFile

let private loadScriptFromSourceWithIncludesWithIdentity
    (scriptIdentity: string)
    (hostRootDirectory: string)
    (deniedPathGlobs: string list)
    (includeRootDirectory: string)
    (entryFile: string)
    (entrySource: string)
    (resolveImportedSource: string -> string option) =
    let fullHostRootDirectory = Path.GetFullPath(hostRootDirectory)
    let fullIncludeRootDirectory = Path.GetFullPath(includeRootDirectory)
    let fullEntryFile = Path.GetFullPath(entryFile)
    let deniedToken = deniedPathGlobs |> deniedPathGlobsCacheToken
    let cacheKey = $"{fullHostRootDirectory}::{deniedToken}::embedded::{fullIncludeRootDirectory}::{fullEntryFile}"

    loadCachedScript cacheKey (fun () ->
        loadFScriptFromSourceWithIncludes
            scriptIdentity
            fullHostRootDirectory
            deniedPathGlobs
            fullIncludeRootDirectory
            fullEntryFile
            entrySource
            resolveImportedSource)

let loadScriptFromSourceWithIncludesWithDeniedPathGlobs
    (hostRootDirectory: string)
    (deniedPathGlobs: string list)
    (includeRootDirectory: string)
    (entryFile: string)
    (entrySource: string)
    (resolveImportedSource: string -> string option) =
    let scriptIdentity =
        Path.GetRelativePath(includeRootDirectory, entryFile).Replace('\\', '/')
        |> sprintf "file:%s"
    loadScriptFromSourceWithIncludesWithIdentity
        scriptIdentity
        hostRootDirectory
        deniedPathGlobs
        includeRootDirectory
        entryFile
        entrySource
        resolveImportedSource

let loadScriptFromSourceWithIncludesWithDeniedPathGlobsAndIdentity
    (scriptIdentity: string)
    (hostRootDirectory: string)
    (deniedPathGlobs: string list)
    (includeRootDirectory: string)
    (entryFile: string)
    (entrySource: string)
    (resolveImportedSource: string -> string option) =
    loadScriptFromSourceWithIncludesWithIdentity
        scriptIdentity
        hostRootDirectory
        deniedPathGlobs
        includeRootDirectory
        entryFile
        entrySource
        resolveImportedSource

let loadScriptFromSourceWithIncludes
    (hostRootDirectory: string)
    (includeRootDirectory: string)
    (entryFile: string)
    (entrySource: string)
    (resolveImportedSource: string -> string option) =
    loadScriptFromSourceWithIncludesWithDeniedPathGlobs
        hostRootDirectory
        [ ".git" ]
        includeRootDirectory
        entryFile
        entrySource
        resolveImportedSource
