namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        // A private synchronous selector returns a read loan into one input.
        // Its nominal CLR return type alone never grants owning authority.
        private sealed record ReturnedFieldLoan(string Parameter, string Field);
        private Dictionary<string, int>? returnedFieldLastMention;

        private Method ReadReturnedFieldLoan(string name, NominalType referent, IReadOnlyList<Parameter> parameters,
            string? owner, bool isPublic, bool routine, bool constructor, bool staticMethod,
            bool suspend, string? actorKey, bool signatureOnly)
        {
            if (owner is not null || isPublic || routine || constructor || staticMethod || suspend ||
                actorKey is not null || signatureOnly || name == "main" ||
                parameters.Count != 1 || parameters[0].Mode != ParameterMode.Borrow)
                throw Error("LIFETIME", "returned field Borrow requires one readonly input in a private synchronous function");

            Expect("{");
            int start = index;
            Expect("return");
            Take("borrow!");
            if (Current.Text != parameters[0].Name)
                throw Error("LIFETIME", "returned field loan must project the declared borrowed input");
            index++;
            Expect(".");
            string field = Name();
            if (!Take(";") || Current.Text != "}")
                throw Error("LIFETIME", "returned field loan requires a direct field projection");
            int end = index;
            Expect("}");
            return new Method(name, currentScope.Unit.Identity, null, false, false, false,
                referent, parameters, start, end, FieldLoan: new ReturnedFieldLoan(parameters[0].Name, field));
        }

        private void ValidateReturnedFieldLoan(Method declaration)
        {
            if (declaration.FieldLoan is not { } loan) return;
            NominalType input = declaration.Parameters[0].Type;
            if (!classes.TryGetValue(input.Name, out Class? parent) || parent.Interface || parent.ActorState ||
                parent.Unit != declaration.Unit ||
                !classes.TryGetValue(declaration.Result.Name, out Class? child) || child.Interface || child.ActorState ||
                child.Unit != declaration.Unit ||
                !parent.Fields.Any(field => field.Public && field.Name == loan.Field && field.Type == declaration.Result))
                throw Error("LIFETIME", "returned loan requires a public ordinary nominal field of the exact referent type");
        }

        private void EmitReturnedFieldLoan(Method declaration, ReturnedFieldLoan loan)
        {
            Binding input = Lookup(loan.Parameter);
            // This projected, escaping result contract exceeds the current
            // scalar ownership-report schema. Do not invent a MIR graph.
            borrowObserver?.Unavailable("returned field loan requires a checked projected result graph");
            Line(2, $"return {input.Code}.{FieldIdentifier(loan.Field)};");
            index = declaration.BodyEnd;
        }

        private Value CallReturnedFieldLoan(Method target, ReturnedFieldLoan loan)
        {
            if (method!.Unit != target.Unit || method.ActorKey is not null || inStateGuard ||
                taskCaptureScope >= 0)
                throw Error("LIFETIME", "returned field loan requires a local root or ordinary synchronous caller");
            Expect("(");
            Parameter parameter = target.Parameters[0];
            Value input = Expression(expected: parameter.Type, argumentMode: ParameterMode.Borrow);
            RequireType(input, parameter.Type);
            if (input.Binding is not { Owns: true } root || input.Path.Length != 0 ||
                input.Mode is not (Access.Place or Access.Borrow))
                throw Error("LIFETIME", "returned field loan requires a proven live owning input place");
            EnsureReadable(input);
            Expect(")");
            borrowObserver?.Unavailable("returned field loan requires a checked projected result graph");
            return new Value(target.Result, Access.Borrow,
                $"NominalProgram.{CallableCode(target)}({input.Code})", root,
                Writable: false, Path: "." + loan.Field, ReturnedFieldBorrow: true);
        }

        private static Loan ReturnedOrLexicalLoan(Value value, Binding root, bool writable)
        {
            // A reborrow of an existing returned view must keep the original
            // parent root, even if the first alias reaches its last use.
            if (root.Loan is { ReturnedField: true } inherited)
                return new Loan(inherited.Root, inherited.Path + value.Path, false, returnedField: true);
            return new Loan(root, value.Path, writable, returnedField: value.ReturnedFieldBorrow);
        }

        private void EndUnusedReturnedFieldLoans()
        {
            // Only retire at a root lexical statement boundary. Loops, try
            // regions, nested scopes and actor/task bodies retain the checked
            // loans through their existing control-flow join. The conservative
            // token scan counts every remaining occurrence of the binding name;
            // active lexical locals cannot be shadowed.
            if (scopes.Count != 1 || nonRetiringFlowDepth != 0 || inStateGuard ||
                method!.ActorKey is not null || taskCaptureScope >= 0 || callLoans.Count != 0)
                return;
            Loan[] active = ActiveLocalLoans.Where(loan => loan.ReturnedField && !loan.Mutable &&
                loan.Borrower is not null).ToArray();
            if (active.Length == 0) return;
            if (returnedFieldLastMention is null)
            {
                returnedFieldLastMention = new(StringComparer.Ordinal);
                for (int at = method.BodyStart; at < method.BodyEnd; at++)
                    returnedFieldLastMention[tokens[at].Text] = at;
            }
            foreach (Loan loan in active)
            {
                Binding borrower = loan.Borrower!;
                if (returnedFieldLastMention.TryGetValue(borrower.Name, out int last) && last >= index)
                    continue;
                borrowObserver?.EndLoan(loan, Current.Offset);
                borrower.Live = false;
            }
        }
    }
}
