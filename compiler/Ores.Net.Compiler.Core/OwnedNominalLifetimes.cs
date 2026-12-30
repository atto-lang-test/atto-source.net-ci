namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        // The source borrow contract survives signature resolution. The CLR
        // reference is only used for an immediate, checked scalar projection.
        private sealed record LifetimeSelector(IReadOnlyList<string> Binders, string ResultLifetime,
            string? Condition, string? TrueOrigin, string FinalOrigin);

        private Method ReadLifetimeSelector(string name, string? owner, bool isPublic, bool routine,
            bool constructor, bool staticMethod, bool suspend, string? actorKey, bool signatureOnly)
        {
            if (owner is not null || isPublic || routine || constructor || staticMethod || suspend ||
                actorKey is not null || signatureOnly || sourceScopes.Length != 1 ||
                currentScope.ModuleName is not null || currentScope.Imports.Count != 0 || name == "main")
                throw Error("LIFETIME", "named lifetime selectors require a private synchronous top-level function in a single source unit");

            Expect("<");
            var binders = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                Token verb = Current;
                if (!Take("lt") && !Take("lifetime"))
                    throw Error("LIFETIME", "expected a named lt! binder");
                Token bang = Current;
                if (!Take("!") || bang.Offset != verb.Offset + verb.Text.Length ||
                    bang.Offset + 1 >= currentScope.Unit.Source.Length ||
                    currentScope.Unit.Source[bang.Offset + 1] is not (' ' or '\t' or '\r' or '\n' or '\v' or '\f'))
                    throw Error("LIFETIME", "lt! must be contiguous and followed by whitespace");
                string lifetime = Name();
                if (lifetime is "static" or "lt" or "lifetime" || binders.Count == 2 || !binders.Add(lifetime))
                    throw Error("LIFETIME", "invalid, duplicate or excessive lifetime binder");
            } while (Take(","));
            Expect(">");

            Expect("(");
            var parameters = new List<Parameter>();
            do
            {
                NominalType type;
                string? lifetime = null;
                if (Take("bool")) type = Bool;
                else (type, lifetime) = ReadNamedBorrow(binders);
                string parameterName = Name();
                if (parameters.Any(parameter => parameter.Name == parameterName))
                    throw Error("DUPLICATE", "parameter " + parameterName);
                parameters.Add(new Parameter(parameterName, type,
                    lifetime is null ? ParameterMode.Value : ParameterMode.Borrow, lifetime));
            } while (Take(","));
            Expect(")");
            Expect("->");
            (NominalType result, string resultLifetime) = ReadNamedBorrow(binders);

            string Origin()
            {
                string origin = Current.Text;
                if (!parameters.Any(parameter => parameter.Name == origin && parameter.NamedLifetime is not null))
                    throw Error("LIFETIME", "returned origin must be a direct borrowed parameter");
                index++;
                if (!Take(";")) throw Error("LIFETIME", "returned origin must be a direct borrowed parameter");
                return origin;
            }

            Expect("{");
            int start = index;
            string? condition = null, trueOrigin = null;
            if (Take("if"))
            {
                condition = Name();
                Expect("do");
                Expect("return");
                trueOrigin = Origin();
                Expect("fi");
            }
            Expect("return");
            string finalOrigin = Origin();
            int end = index;
            Expect("}");
            return new Method(name, currentScope.Unit.Identity, null, false, false, false,
                result, parameters, start, end,
                NamedLifetime: new LifetimeSelector(binders.ToArray(), resultLifetime, condition, trueOrigin, finalOrigin));
        }

        private (NominalType Type, string Lifetime) ReadNamedBorrow(HashSet<string> binders)
        {
            Expect("Borrow");
            Expect("<");
            var type = new NominalType(currentScope.Canonical(Name()));
            Expect(",");
            if (!Take("lt") || !Take("="))
                throw Error("LIFETIME", "lifetime type argument must use lt=name");
            string lifetime = Name();
            if (!binders.Contains(lifetime)) throw Error("LIFETIME", "unbound lifetime " + lifetime);
            Expect(">");
            return (type, lifetime);
        }

        private void ValidateLifetimeSelector(Method declaration)
        {
            if (declaration.NamedLifetime is not { } selector) return;
            if (!selector.Binders.Contains(selector.ResultLifetime) || declaration.Parameters.Any(parameter =>
                parameter.NamedLifetime is { } lifetime && !selector.Binders.Contains(lifetime)))
                throw Error("LIFETIME", "borrow refers to an unbound lifetime");
            if (selector.Condition is { } condition && !declaration.Parameters.Any(parameter =>
                parameter.Name == condition && parameter.Type == Bool))
                throw Error("LIFETIME", "selector condition must be a boolean parameter");
            void CheckOrigin(string origin)
            {
                if (!declaration.Parameters.Any(parameter => parameter.Name == origin &&
                    parameter.Type == declaration.Result && parameter.NamedLifetime == selector.ResultLifetime))
                    throw Error("LIFETIME", "returned origin must be a direct parameter bound to the result lifetime and type");
            }
            if (selector.TrueOrigin is { } trueOrigin) CheckOrigin(trueOrigin);
            CheckOrigin(selector.FinalOrigin);
            foreach (NominalType type in declaration.Parameters.Where(parameter => parameter.NamedLifetime is not null)
                .Select(parameter => parameter.Type).Append(declaration.Result))
            {
                if (!classes.TryGetValue(type.Name, out Class? owner) || owner.Interface || owner.ActorState ||
                    owner.Unit != declaration.Unit)
                    throw Error("LIFETIME", "borrowed lifetime referent must be a local ordinary class");
            }
        }

        private void EmitLifetimeSelector(Method declaration, LifetimeSelector selector)
        {
            if (selector.Condition is { } condition)
            {
                Binding test = Lookup(condition), origin = Lookup(selector.TrueOrigin!);
                borrowObserver?.Read(test, Current.Offset);
                borrowObserver?.IfStart();
                borrowObserver?.Read(origin, Current.Offset);
                borrowObserver?.Return(ActiveLocalLoans, Current.Offset);
                borrowObserver?.IfElse();
                Line(2, $"if ({test.Code}) return {origin.Code};");
                borrowObserver?.IfEnd();
            }
            Binding final = Lookup(selector.FinalOrigin);
            borrowObserver?.Read(final, Current.Offset);
            borrowObserver?.Return(ActiveLocalLoans, Current.Offset);
            Line(2, $"return {final.Code};");
            index = declaration.BodyEnd;
        }

        private Value CallLifetimeProjection(Method target)
        {
            if (method!.Unit != target.Unit || method.ActorKey is not null || inStateGuard)
                throw Error("LIFETIME", "named lifetime selector cannot cross a unit or actor boundary");
            Expect("(");
            var actual = new List<string>();
            var loans = new List<Loan>();
            var origins = new Dictionary<string, Loan>(StringComparer.Ordinal);
            try
            {
                foreach (Parameter parameter in target.Parameters)
                {
                    if (actual.Count != 0) Expect(",");
                    if (parameter.NamedLifetime is null && (Current.Text is "true" or "false"))
                    {
                        actual.Add(Current.Text);
                        index++;
                        continue;
                    }
                    // Argument evaluation is bounded to named places or boolean
                    // copies. No expression here can move, modify or suspend.
                    Binding binding = Lookup(Name());
                    Value value = BindingPlace(binding);
                    RequireType(value, parameter.Type);
                    EnsureReadable(value);
                    if (parameter.NamedLifetime is not null)
                    {
                        if (!binding.Owns || value.Mode != Access.Place)
                            throw Error("LIFETIME", "named lifetime arguments require live owned local places");
                        var loan = new Loan(binding, "", false);
                        callLoans.Add(loan);
                        loans.Add(loan);
                        origins.Add(parameter.Name, loan);
                        borrowObserver?.BeginLoan(loan, Current.Offset);
                    }
                    actual.Add(value.Code);
                }
                Expect(")");
                // There is no general source borrow result that a caller could
                // store, move, return, or use across await.
                if (!Take("."))
                {
                    borrowObserver?.Unavailable("named borrow result rejected by the immediate projection source contract");
                    throw Error("LIFETIME", "named borrow result requires an immediate immutable int field read");
                }
                string member = Name();
                Class owner = classes[target.Result.Name];
                Field? field = owner.Fields.Find(candidate => candidate.Name == member);
                if (field is null || !field.Public || field.Type != Int || field.Rebind || field.Writable || Current.Text == "(")
                {
                    borrowObserver?.Unavailable("named borrow result rejected by the immutable projection source contract");
                    throw Error("LIFETIME", "named borrow result requires an immediate immutable int field read");
                }
                LifetimeSelector selector = target.NamedLifetime!;
                if (selector.TrueOrigin is { } first && first != selector.FinalOrigin)
                {
                    borrowObserver?.IfStart();
                    borrowObserver?.ReadThrough(origins[first], Current.Offset);
                    borrowObserver?.IfElse();
                    borrowObserver?.ReadThrough(origins[selector.FinalOrigin], Current.Offset);
                    borrowObserver?.IfEnd();
                }
                else borrowObserver?.ReadThrough(origins[selector.FinalOrigin], Current.Offset);
                return new Value(Int, Access.Value,
                    $"NominalProgram.{CallableCode(target)}({string.Join(", ", actual)}).{FieldIdentifier(member)}");
            }
            finally
            {
                foreach (Loan loan in loans)
                {
                    borrowObserver?.EndLoan(loan, Current.Offset);
                    callLoans.Remove(loan);
                }
            }
        }
    }
}
