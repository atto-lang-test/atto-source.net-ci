using System.Text.Json;

namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        private static readonly NominalType HttpExchange = new("HttpExchange");
        private static readonly NominalType HttpHandler = new("HttpHandler");
        private static readonly NominalType HttpServer = new("HttpServer");
        private static readonly NominalType HttpTicket = new("HttpTicket");
        private static readonly NominalType HttpMail = new("ActorMail", new NominalType("String"));
        private static readonly NominalType HttpRequest = new("HttpRequest");
        private static readonly NominalType HttpResponse = new("HttpResponse");
        private static readonly NominalType UnaryHttpMail = new("ActorMail", new NominalType("HttpRequest"));
        private static readonly NominalType ResponseFuture = new("Future", new NominalType("void"));

        private sealed class HttpActor(string key, Method receive, bool isolated, bool unary)
        {
            internal string Key { get; } = key;
            internal Method Receive { get; } = receive;
            internal bool Isolated { get; } = isolated;
            internal bool Unary { get; } = unary;
            internal bool EndAfterResponse { get; set; }
        }

        private readonly Dictionary<string, HttpActor> httpActors = new(StringComparer.Ordinal);
        private bool usesHttp;
        private bool actorTerminalAwait;

        private static bool IsHttpNativeType(NominalType type) =>
            type == HttpExchange || type == HttpHandler || type == HttpServer || type == HttpMail ||
            type == UnaryHttpMail || type == HttpRequest;

        private void ReadInterface(bool isPublic)
        {
            string name = currentScope.Canonical(Name());
            var owner = new Class(name, currentScope.Unit.Identity, isPublic, interfaceType: true);
            if (!classes.TryAdd(name, owner)) throw Error("DUPLICATE", "interface " + name);
            Expect("as");
            while (!Take("end"))
            {
                Method member = ReadMethod(owner.Name, true, signatureOnly: true);
                if (!owner.Methods.TryGetValue(member.Name, out List<Method>? overloads))
                    owner.Methods.Add(member.Name, overloads = []);
                if (overloads.Any(candidate => candidate.Parameters.Count == member.Parameters.Count))
                    throw Error("OVERLOAD", "duplicate interface method arity");
                overloads.Add(member);
            }
        }

        private void ReadHttpActor()
        {
            bool unary = Take("unary");
            if (unary) Expect("http");
            bool isolated = !unary && Take("isolated");
            if (!isolated && !unary) Take("shared");
            Expect("actor");
            string name = Name();
            string key = currentScope.ModuleName is null ? name : currentScope.ModuleName + "." + name;
            if (unary)
            {
                Expect("receives"); Expect("HttpRequest"); Expect("sends"); Expect("HttpResponse");
            }
            Expect("as");
            if (!Take("susp") && !Take("suspends")) Expect("async");
            Method receive = ReadMethod(null, isPublic: false, suspend: true, actorKey: key);
            if (receive.Name != "receive" || receive.Parameters.Count != 1 ||
                receive.Parameters[0].Type != (unary ? UnaryHttpMail : HttpMail) ||
                receive.Result != (unary ? HttpResponse : Void))
                throw Error("ACTOR", "HTTP actor receive does not match its nominal request/response contract");
            Expect("end");
            receive = receive with { Name = "actor_" + name + "_receive" };
            if (!httpActors.TryAdd(key, new HttpActor(key, receive, isolated, unary)))
                throw Error("DUPLICATE", "HTTP actor " + key);
            usesHttp = true;
        }

        private void EmitActorBindings()
        {
            Line(1, "internal static ActorHttpEndpoint BindHttpActor(string name) => name switch");
            Line(1, "{");
            foreach (HttpActor actor in httpActors.Values)
            {
                string key = "\"" + JsonEncodedText.Encode(actor.Key) + "\"";
                string kind = actor.Isolated ? "Private" : "Shared";
                if (actor.Unary)
                {
                    Line(2, $"{key} => ActorHttpEndpoint.Unary(ActorKind.{kind}, static (context, request) =>");
                    Line(3, $"{CallableCode(actor.Receive)}(new SourceUnaryHttpMail(context, request))),");
                    continue;
                }
                Line(2, $"{key} => new ActorHttpEndpoint(ActorKind.{kind}, static (context, exchange) =>");
                Line(2, "{");
                Line(3, "var mail = new SourceHttpMail(context, exchange);");
                Line(3, $"{CallableCode(actor.Receive)}(mail);");
                Line(3, "mail.ValidateTerminalAwait();");
                Line(2, "}) { AfterResponse = static (context, runtime) => runtime.Stop(context.Self), " +
                    $"SourceEndsAfterResponse = {actor.EndAfterResponse.ToString().ToLowerInvariant()} }},");
            }
            Line(2, "_ => throw new ArgumentException(\"Unknown compiled HTTP actor\", nameof(name))");
            Line(1, "};");
        }

        private Value HttpIntrinsic()
        {
            usesHttp = true;
            Expect(".");
            string intrinsic = Name();
            switch (intrinsic)
            {
                case "handler":
                {
                    Expect("(");
                    string encoded = ReadTextLiteral();
                    Expect(")");
                    using JsonDocument document = JsonDocument.Parse(encoded);
                    string name = document.RootElement.GetString()!;
                    if (!httpActors.ContainsKey(name))
                        throw Error("ACTOR", "handler does not select a compiled actor " + name);
                    return new Value(HttpHandler, Access.Owned,
                        $"new SourceHttpHandler(NominalProgram.BindHttpActor({encoded}))", Writable: true);
                }
                case "listen":
                {
                    if (!method!.Suspend || method.ActorKey is not null)
                        throw Error("EFFECT", "http.listen requires the suspended root supervisor");
                    string arguments = Arguments([
                        new Parameter("address", Text, ParameterMode.Value),
                        new Parameter("port", Int, ParameterMode.Value),
                        new Parameter("backlog", Int, ParameterMode.Value),
                        new Parameter("maximum_body", Int, ParameterMode.Value),
                        new Parameter("timeout", Int, ParameterMode.Value)
                    ]);
                    return new Value(HttpServer, Access.Owned,
                        $"SourceHttpEnvironment.Listen({arguments})", Writable: true);
                }
                case "claim":
                {
                    if (method!.ActorKey is null || httpActors[method.ActorKey].Unary)
                        throw Error("ACTOR", "http.claim requires an ordinary authenticated HTTP actor receive");
                    string arguments = Arguments([new Parameter("ticket", HttpTicket, ParameterMode.Borrow)]);
                    return new Value(HttpExchange, Access.Owned, $"{arguments}.Claim()", Writable: true);
                }
                case "response":
                {
                    if (method!.ActorKey is null || !httpActors[method.ActorKey].Unary)
                        throw Error("ACTOR", "typed http.response return is reserved for a declared unary actor");
                    string arguments = Arguments([
                        new Parameter("status", Int, ParameterMode.Value),
                        new Parameter("content_type", Text, ParameterMode.Value),
                        new Parameter("body", Text, ParameterMode.Value)]);
                    return new Value(HttpResponse, Access.Owned,
                        $"SourceUnaryHttpRequest.Response({arguments})");
                }
                default:
                    throw Error("HTTP", "unsupported HTTP intrinsic " + intrinsic);
            }
        }

        private Value HttpMember(Value receiver, string member)
        {
            EnsureReadable(receiver);
            if (receiver.Type == UnaryHttpMail)
            {
                if (member != "value") throw Error("ACTOR", "unary mail grants only its typed request");
                return new Value(HttpRequest, Access.Borrow, receiver.Code + ".Value", receiver.Binding);
            }
            if (receiver.Type == HttpRequest)
            {
                if (member == "body_text")
                {
                    Expect("("); Expect(")");
                    return new Value(new NominalType("Future", Text), Access.Owned,
                        $"Task.FromResult({receiver.Code}.BodyText())", ImmediateAwait: receiver.Code + ".BodyText()");
                }
                if (member == "method" || member == "target")
                    return new Value(Text, Access.Value, receiver.Code + (member == "method" ? ".Method" : ".Target"));
                if (member == "header") return ExchangeRead(receiver, "Header", Text, Text);
                throw Error("ACTOR", "unary request grants read-only authority, no claim/respond");
            }
            if (receiver.Type == HttpMail)
            {
                if (member != "value")
                    throw Error("ACTOR", "HTTP ActorMail grants only its opaque claim token");
                return new Value(HttpTicket, Access.Borrow, receiver.Code + ".Value", receiver.Binding);
            }
            if (receiver.Type == HttpHandler)
                return HandlerMember(receiver, member);
            if (receiver.Type == HttpServer)
                return ListenerMember(receiver, member);
            return ExchangeMember(receiver, member);
        }

        private Value HandlerMember(Value receiver, string member)
        {
            switch (member)
            {
                case "isolated": return new Value(Bool, Access.Value, receiver.Code + ".Isolated");
                case "created": return new Value(Int, Access.Value, receiver.Code + ".Created");
                case "reused": return new Value(Int, Access.Value, receiver.Code + ".Reused");
                case "pooled":
                {
                    if (receiver.Mode != Access.Owned)
                        throw Error("OWNERSHIP", "pooled handler configuration consumes a fresh or explicitly transferred descriptor");
                    string size = Arguments([new Parameter("size", Int, ParameterMode.Value)]);
                    return new Value(HttpHandler, Access.Owned, $"{receiver.Code}.Pooled({size})", Writable: true);
                }
                case "dispatch":
                {
                    string exchange = Arguments([new Parameter("exchange", HttpExchange, ParameterMode.MutBorrow)],
                        receiver);
                    return new Value(Void, Access.Value, $"{receiver.Code}.Dispatch({exchange})");
                }
                default:
                    throw Error("HTTP", "unsupported HttpHandler operation " + member);
            }
        }

        private Value ListenerMember(Value receiver, string member)
        {
            if (method!.ActorKey is not null)
                throw Error("HTTP", "the root listener cannot enter an actor receive");
            switch (member)
            {
                case "port": return new Value(Int, Access.Value, receiver.Code + ".Port");
                case "accept":
                    Expect("("); Expect(")");
                    return new Value(new NominalType("Future", HttpExchange), Access.Owned,
                        receiver.Code + ".AcceptAsync()");
                case "shutdown":
                {
                    string timeout = Arguments([new Parameter("timeout", Int, ParameterMode.Value)]);
                    return new Value(ResponseFuture, Access.Owned,
                        $"{receiver.Code}.ShutdownAsync({timeout})");
                }
                default:
                    throw Error("HTTP", "unsupported HttpServer operation " + member);
            }
        }

        private Value ExchangeMember(Value receiver, string member)
        {
            NominalType? propertyType = member switch
            {
                "method" or "target" or "operation_id" => Text,
                "path_size" or "pipeline_id" or "contract_id" => Int,
                "can_respond" => Bool,
                _ => null
            };
            if (propertyType is not null)
            {
                string property = member switch
                {
                    "method" => "Method", "target" => "Target", "operation_id" => "OperationId",
                    "path_size" => "PathSize", "pipeline_id" => "PipelineId", "contract_id" => "ContractId",
                    "can_respond" => "CanRespond",
                    _ => throw Error("HTTP", "unknown exchange property")
                };
                return new Value(propertyType, Access.Value, receiver.Code + "." + property);
            }
            switch (member)
            {
                case "body_text":
                    Expect("("); Expect(")");
                    return new Value(new NominalType("Future", Text), Access.Owned,
                        $"Task.FromResult({receiver.Code}.BodyText())",
                        ImmediateAwait: receiver.Code + ".BodyText()");
                case "path_at":
                    return ExchangeRead(receiver, "PathAt", Int, Text);
                case "header":
                    return ExchangeRead(receiver, "Header", Text, Text);
                case "query":
                    return ExchangeRead(receiver, "Query", Text, Text);
                case "param":
                    return ExchangeRead(receiver, "Param", Text, Text);
                case "param_size":
                    return ExchangeRead(receiver, "ParamSize", Text, Int);
                case "set_header":
                    return ExchangeMutate(receiver, "SetHeader", [
                        new Parameter("name", Text, ParameterMode.Value),
                        new Parameter("value", Text, ParameterMode.Value)]);
                case "add_param":
                    return ExchangeMutate(receiver, "AddParam", [
                        new Parameter("name", Text, ParameterMode.Value),
                        new Parameter("value", Text, ParameterMode.Value)]);
                case "set_route":
                    return ExchangeMutate(receiver, "SetRoute", [
                        new Parameter("operation", Text, ParameterMode.Value),
                        new Parameter("pipeline", Int, ParameterMode.Value),
                        new Parameter("contract", Int, ParameterMode.Value)]);
                case "respond":
                {
                    EnsureWritable(receiver);
                    string arguments = Arguments([
                        new Parameter("status", Int, ParameterMode.Value),
                        new Parameter("content_type", Text, ParameterMode.Value),
                        new Parameter("body", Text, ParameterMode.Value)], receiver, mutableReceiver: true);
                    return new Value(ResponseFuture, Access.Owned, $"{receiver.Code}.Respond({arguments})",
                        ResponseFuture: true);
                }
                default:
                    throw Error("HTTP", "unsupported HttpExchange operation " + member);
            }
        }

        private Value ExchangeRead(Value receiver, string methodName, NominalType parameter, NominalType result)
        {
            string arguments = Arguments([new Parameter("value", parameter, ParameterMode.Value)], receiver);
            return new Value(result, Access.Value, $"{receiver.Code}.{methodName}({arguments})");
        }

        private Value ExchangeMutate(Value receiver, string methodName, IReadOnlyList<Parameter> parameters)
        {
            EnsureWritable(receiver);
            string arguments = Arguments(parameters, receiver, mutableReceiver: true);
            return new Value(Void, Access.Value, $"{receiver.Code}.{methodName}({arguments})");
        }

        private Value AwaitValue(Value future)
        {
            if (!method!.Suspend || !future.Type.Future)
                throw Error("EFFECT", "await requires a suspending callable and typed Future");
            NominalType result = future.Type.Argument!;
            if (method.ActorKey is not null)
            {
                if (future.ImmediateAwait is { } completed && result == Text)
                    return new Value(Text, Access.Value, completed);
                if (httpActors[method.ActorKey].Unary)
                    throw Error("ACTOR", "unary actor suspension requires a typed request future");
                if (!future.ResponseFuture || !result.Void || actorTerminalAwait)
                    throw Error("ACTOR", "HTTP actor can suspend only on its admitted response in this profile");
                actorTerminalAwait = true;
                Binding mail = Lookup(method.Parameters[0].Name);
                future = ConsumeIntrinsicReceiver(future);
                return new Value(Void, Access.Value, $"{mail.Code}.AwaitResponse({future.Code})");
            }
            future = ConsumeIntrinsicReceiver(future);
            return new Value(result, result.Owned ? Access.Owned : Access.Value,
                result.Void ? $"await {future.Code}" : $"(await {future.Code})", Writable: result.Owned && !result.Shared);
        }

        private bool TryStatement(int indentation)
        {
            if (method!.Constructor) RequireCompleteConstructor();
            Expect("{");
            Dictionary<Binding, bool> before = LiveBindings();
            Line(indentation, "try");
            Line(indentation, "{");
            scopes.Add(new Dictionary<string, Binding>(StringComparer.Ordinal));
            bool successReturns = Statements(indentation + 1, "}");
            Expect("}");
            LeaveScope();
            Dictionary<Binding, bool> afterSuccess = LiveBindings();
            Line(indentation, "}");
            Expect("catch");
            Expect("(");
            _ = Name();
            Expect(")"); Expect("{");
            // A failing expression may already have consumed an owner.
            // Only owners live on both possible paths remain usable.
            Join(before, afterSuccess);
            Line(indentation, "catch (Exception)");
            Line(indentation, "{");
            scopes.Add(new Dictionary<string, Binding>(StringComparer.Ordinal));
            bool catchReturns = Statements(indentation + 1, "}");
            Expect("}");
            LeaveScope();
            Line(indentation, "}");
            if (catchReturns) Restore(afterSuccess);
            return successReturns && catchReturns;
        }
    }
}
