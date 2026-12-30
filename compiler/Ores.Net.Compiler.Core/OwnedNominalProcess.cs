namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        private const string FileModule = "@atto.std/fs.atto";
        private const string SqliteModule = "@atto.std/db/sqlite.atto";
        private static readonly NominalType TextTailType = new("SourceTextTail");
        private static readonly NominalType SqliteConnectionType = new("SourceSqliteConnection");
        private static readonly NominalType SqliteStatementType = new("SourceSqliteStatement");
        private static readonly NominalType DbErrorType = new("DbError");
        private static readonly NominalType SelectPlanType = new("SelectPlan");
        private static readonly NominalType SelectResultType = new("SelectResult");
        private static readonly NominalType LineResultType = new("Result",
            new NominalType("Option", new NominalType("String")), new NominalType("IoError"));
        private long nextSelectSite;

        private static bool IsProcessModule(string identity) => identity is FileModule or SqliteModule;

        private static bool IsProcessNativeType(NominalType type) => type == TextTailType ||
            type == SqliteConnectionType || type == SqliteStatementType || type == DbErrorType ||
            type == SelectPlanType || type == SelectResultType;

        private bool TryReadProcessType(out NominalType type)
        {
            if (Take("SelectPlan")) { type = SelectPlanType; return true; }
            if (Take("SelectResult")) { type = SelectResultType; return true; }
            if (currentScope.Imports.TryGetValue(Current.Text, out var imported) && IsProcessModule(imported.TargetIdentity))
            {
                index++;
                Expect(".");
                string name = Name();
                type = (imported.TargetIdentity, name) switch
                {
                    (FileModule, "TextTail") => TextTailType,
                    (SqliteModule, "Connection") => SqliteConnectionType,
                    (SqliteModule, "Statement") => SqliteStatementType,
                    (SqliteModule, "DbError") => DbErrorType,
                    _ => throw Error("TYPE", "unknown hosted module type " + name)
                };
                return true;
            }
            type = null!;
            return false;
        }

        private Value ProcessOperation(NominalType success, NominalType error, string call) =>
            new(new NominalType("Result", success, error), Access.Owned, $"GuestProcessIo.Wrap({call})", Writable: true);

        private Value ProcessModuleCall(string module, string operation)
        {
            if (method!.ActorKey is not null || inStateGuard)
                throw Error("EFFECT", "source file and database capabilities require root admission");
            if (module == FileModule && operation == "open_text_tail")
            {
                string args = Arguments([new Parameter("path", Text, ParameterMode.Value),
                    new Parameter("window", Int, ParameterMode.Value)]);
                return ProcessOperation(TextTailType, IoErrorValue, $"SourceHttpEnvironment.OpenTextTail({args})");
            }
            if (module == SqliteModule && operation == "open_readonly")
            {
                string args = Arguments([new Parameter("path", Text, ParameterMode.Value)]);
                return ProcessOperation(SqliteConnectionType, DbErrorType, $"SourceHttpEnvironment.OpenSqliteReadonly({args})");
            }
            throw Error("CALL", "unknown checked hosted module operation " + operation);
        }

        private Value ProcessNativeMember(Value receiver, string member)
        {
            if (receiver.Type == DbErrorType)
            {
                EnsureReadable(receiver);
                return member switch
                {
                    "message" => new Value(Text, Access.Value, receiver.Code + ".Message"),
                    "code" => new Value(Int, Access.Value, receiver.Code + ".Code"),
                    _ => throw Error("TYPE", "unknown DbError property " + member)
                };
            }
            if (receiver.Type == SelectResultType)
            {
                if (member == "index") return new Value(Int, Access.Value, receiver.Code + ".Index");
                if (member != "value" || receiver.Binding is { SelectedValueLive: false })
                    throw Error("MOVED", "selection result value is unavailable");
                return new Value(LineResultType, Access.Borrow, receiver.Code + ".Value", receiver.Binding,
                    Path: ".value", MoveCode: receiver.Code + ".TakeValue()");
            }
            if (receiver.Type == SelectPlanType)
            {
                if (member != "close") throw Error("CALL", "unknown SelectPlan operation " + member);
                Expect("("); Expect(")");
                receiver = ConsumeIntrinsicReceiver(receiver);
                return new Value(Void, Access.Value, receiver.Code + ".Close()");
            }
            if (receiver.Type == TextTailType)
            {
                switch (member)
                {
                    case "initial_count":
                        EnsureReadable(receiver); Expect("("); Expect(")");
                        return new Value(Int, Access.Value, receiver.Code + ".InitialCount()");
                    case "initial_at":
                        EnsureReadable(receiver);
                        string at = Arguments([new Parameter("index", Int, ParameterMode.Value)], receiver);
                        return new Value(Text, Access.Value, $"{receiver.Code}.InitialAt({at})");
                    case "release_initial":
                        EnsureWritable(receiver); Expect("("); Expect(")");
                        return new Value(Void, Access.Value, receiver.Code + ".ReleaseInitial()");
                    case "close":
                        EnsureWritable(receiver); Expect("("); Expect(")");
                        return ProcessOperation(Bool, IoErrorValue, receiver.Code + ".Close()");
                }
            }
            if (receiver.Type == SqliteConnectionType)
            {
                EnsureWritable(receiver);
                if (member == "prepare")
                {
                    string sql = Arguments([new Parameter("sql", Text, ParameterMode.Value)], receiver, mutableReceiver: true);
                    return ProcessOperation(SqliteStatementType, DbErrorType, $"{receiver.Code}.Prepare({sql})");
                }
                if (member == "close")
                {
                    Expect("("); Expect(")");
                    return ProcessOperation(Bool, DbErrorType, receiver.Code + ".Close()");
                }
            }
            if (receiver.Type == SqliteStatementType)
            {
                switch (member)
                {
                    case "bind_text":
                        EnsureWritable(receiver);
                        string args = Arguments([new Parameter("index", Int, ParameterMode.Value),
                            new Parameter("text", Text, ParameterMode.Value)], receiver, mutableReceiver: true);
                        return ProcessOperation(Bool, DbErrorType, $"{receiver.Code}.BindText({args})");
                    case "step":
                        EnsureWritable(receiver); Expect("("); Expect(")");
                        return ProcessOperation(Bool, DbErrorType, receiver.Code + ".Step()");
                    case "column_text":
                        EnsureReadable(receiver);
                        string column = Arguments([new Parameter("index", Int, ParameterMode.Value)], receiver);
                        return ProcessOperation(Text, DbErrorType, $"{receiver.Code}.ColumnText({column})");
                    case "close":
                        EnsureWritable(receiver); Expect("("); Expect(")");
                        return ProcessOperation(Bool, DbErrorType, receiver.Code + ".Close()");
                }
            }
            throw Error("CALL", "unknown checked process capability operation " + member);
        }

        private string ReadSelectEndpoint()
        {
            if (Take("stdio")) { Expect("."); Expect("in"); return "SourceHttpEnvironment.StdinReadCase()"; }
            if (Take("process")) { Expect("."); Expect("stdin"); return "SourceHttpEnvironment.StdinReadCase()"; }
            Value receiver = Prefix();
            RequireType(receiver, TextTailType);
            EnsureReadable(receiver);
            if (receiver.Binding is not { Owns: true } || receiver.Path.Length != 0)
                throw Error("BORROW", "selection descriptor requires an owned tail endpoint");
            return $"SourceSelectCase.ReadTail({receiver.Code})";
        }

        private Value ReadSelectPlan()
        {
            if (method!.ActorKey is not null || inStateGuard)
                throw Error("EFFECT", "selection plan requires the root process context");
            Expect("."); Expect("from_list"); Expect("("); Expect("[");
            var cases = new List<string>();
            do
            {
                if (cases.Count == 32) throw Error("LIMIT", "selection plan cases");
                Expect("SelectCase"); Expect("."); Expect("read"); Expect("(");
                cases.Add(ReadSelectEndpoint());
                Expect(")");
            } while (Take(",") && Current.Text != "]");
            Expect("]"); Expect(")");
            return new Value(SelectPlanType, Access.Owned,
                $"SourceHttpEnvironment.CreateSelectPlan({string.Join(", ", cases)})", Writable: true);
        }

        private Value ReadSelectExpression()
        {
            if (!method!.Suspend || method.ActorKey is not null || inStateGuard || localLoans.Count != 0 || callLoans.Count != 0)
                throw Error("EFFECT", "selection requires an admitted suspended root without active loans");
            if (!Take("<"))
            {
                Expect("fair"); Expect("from");
                Value plan = Prefix();
                RequireType(plan, SelectPlanType);
                EnsureReadable(plan);
                return new Value(SelectResultType, Access.Owned,
                    $"(await GuestProcessIo.SelectAsync({plan.Code}))", Writable: true);
            }
            NominalType result = ReadType();
            ValidateType(result);
            Expect(">"); Expect("fair"); Expect("over");
            var cases = new List<string>();
            var arms = new List<string>();
            var before = LiveBindings();
            Dictionary<Binding, BindingLiveness>? merged = null;
            while (Take("when"))
            {
                if (cases.Count == 32) throw Error("LIMIT", "selection cases");
                Restore(before);
                Expect("readch"); cases.Add(ReadSelectEndpoint());
                Expect(":"); Expect("val"); string binder = Name(); Expect("->");
                scopes.Add(new Dictionary<string, Binding>(StringComparer.Ordinal));
                Binding line = Bind(binder, LineResultType, owner: true, mutable: false, writable: true);
                Value arm = Expression(expected: result);
                arm = CheckArgument(arm, result, result.Copy ? ParameterMode.Value : ParameterMode.ImplicitTake);
                arms.Add($"{line.Code} => {arm.Code}");
                LeaveScope();
                var after = LiveBindings();
                if (merged is null) merged = after;
                else { Join(merged, after); merged = LiveBindings(); }
                if (!Take(",")) break;
            }
            Expect("end");
            if (merged is null) throw Error("SELECT", "selection requires at least one arm");
            Restore(merged);
            long site = ++nextSelectSite;
            string call = $"(await GuestProcessIo.SelectStaticAsync({site}L, {string.Join(", ", cases)}))";
            return new Value(result, result.Owned ? Access.Owned : Access.Value,
                $"GuestProcessIo.MapSelection<{TypeCode(result)}>({call}, {string.Join(", ", arms)})", Writable: result.Owned);
        }

        private void EmitProcessCoreTypes()
        {
            output.AppendLine("""
                internal sealed class GuestSelectResult
                {
                    internal long Index { get; }
                    private GuestResult<GuestOption<string>, SourceIoError>? value;
                    internal GuestSelectResult(SourceSelectedLine selected)
                    { Index = selected.Index; value = GuestProcessIo.WrapLine(selected.Outcome); }
                    internal GuestResult<GuestOption<string>, SourceIoError> Value =>
                        value ?? throw new InvalidOperationException("Selection value already moved");
                    internal GuestResult<GuestOption<string>, SourceIoError> TakeValue()
                    {
                        var result = Value;
                        value = null;
                        return result;
                    }
                }

                internal static class GuestProcessIo
                {
                    internal static GuestResult<T, E> Wrap<T, E>(SourceOperation<T, E> operation) where E : class =>
                        operation.Error is { } error ? GuestResult<T, E>.Err(error) : GuestResult<T, E>.Ok(operation.Value);
                    internal static GuestResult<GuestOption<string>, SourceIoError> WrapLine(SourceLineOutcome outcome)
                    {
                        if (outcome.Error is { } error)
                            return GuestResult<GuestOption<string>, SourceIoError>.Err(error);
                        return GuestResult<GuestOption<string>, SourceIoError>.Ok(outcome.Line is { } line
                            ? GuestOption<string>.Some(line) : GuestOption<string>.None());
                    }
                    internal static async Task<GuestResult<GuestOption<string>, SourceIoError>> ReadLineAsync() =>
                        WrapLine(await SourceHttpEnvironment.ReadLineAsync());
                    internal static async Task<GuestSelectResult> SelectAsync(SourceSelectPlan plan) =>
                        new(await SourceHttpEnvironment.SelectLineAsync(plan));
                    internal static async Task<GuestSelectResult> SelectStaticAsync(long site, params SourceSelectCase[] cases) =>
                        new(await SourceHttpEnvironment.SelectLineAsync(site, cases));
                    internal static T MapSelection<T>(GuestSelectResult selected,
                        params Func<GuestResult<GuestOption<string>, SourceIoError>, T>[] arms) =>
                        arms[checked((int)selected.Index)](selected.TakeValue());
                }
                """);
        }
    }
}
