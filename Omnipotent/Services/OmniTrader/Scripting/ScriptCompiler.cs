using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Studio;
using System.Reflection;
using System.Runtime.Loader;

namespace Omnipotent.Services.OmniTrader.Scripting
{
    public sealed class ScriptCompileResult
    {
        public bool Success { get; init; }
        public List<StudioDiagnostic> Diagnostics { get; init; } = new();
        public Type? StrategyType { get; init; }
        public string? DisplayName { get; init; }
        public string? Description { get; init; }
        public bool IsUniverse { get; init; }
        internal ScriptLoadContext? Context { get; init; }
        public double ElapsedMs { get; init; }
    }

    /// <summary>Collectible context for one compiled script version. Omnipotent itself resolves from the
    /// default context, so the script's TradingStrategy is the engine's TradingStrategy.</summary>
    internal sealed class ScriptLoadContext : AssemblyLoadContext
    {
        public ScriptLoadContext(string name) : base(name, isCollectible: true) { }
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }

    /// <summary>
    /// Compiles C# strategy scripts in-process. A script is ordinary C# — one or more classes, at
    /// least one deriving from <see cref="ScriptStrategy"/>, <see cref="ScriptUniverseStrategy"/> or
    /// <see cref="TradingStrategy"/> — compiled against the trading API only. The sandbox rejects I/O,
    /// networking, reflection, processes, threads, unsafe code, goto and finalizers, and anything in
    /// Omnipotent outside the trading namespaces; the guard rewriter then bounds every loop and call
    /// depth, so a buggy or hostile script fails its own run instead of the host.
    /// </summary>
    public static class ScriptCompiler
    {
        private const string GlobalUsings = @"
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Text;
global using System.Globalization;
global using System.Threading;
global using System.Threading.Tasks;
global using Omnipotent.Services.OmniTrader.Contracts;
global using Omnipotent.Services.OmniTrader.Strategy;
global using Omnipotent.Services.OmniTrader.Strategy.Params;
global using Omnipotent.Services.OmniTrader.Technicals;
global using Omnipotent.Services.OmniTrader.Scripting;
";

        /// <summary>System namespaces a script may use, matched exactly. A prefix match on "System.Linq" let in
        /// System.Linq.Expressions, whose string-named Call/Property and Lambda().Compile() reach reflection.</summary>
        private static readonly HashSet<string> AllowedNamespaces = new(StringComparer.Ordinal)
        {
            "System.Collections", "System.Collections.Generic", "System.Collections.Concurrent", "System.Collections.Immutable",
            "System.Collections.ObjectModel", "System.Collections.Specialized", "System.Collections.Frozen",
            "System.Linq", "System.Text", "System.Text.RegularExpressions", "System.Globalization",
            "System.Numerics", "System.Buffers", "System.Buffers.Binary", "System.Buffers.Text",
            "System.Threading.Tasks",
        };

        /// <summary>The trading API, matched by prefix (everything under these is trading code).</summary>
        private static readonly string[] AllowedPrefixes =
        {
            "Omnipotent.Services.OmniTrader.Contracts", "Omnipotent.Services.OmniTrader.Strategy",
            "Omnipotent.Services.OmniTrader.Technicals", "Omnipotent.Services.OmniTrader.Scripting",
        };

        /// <summary>Namespaces whose types hand out reflection: no member may return one of their types.</summary>
        private static readonly string[] ReflectiveNamespaces = { "System.Reflection", "System.Linq.Expressions", "System.Runtime.Loader", "System.Runtime.InteropServices" };

        /// <summary>Types in the root System namespace (or allowed ones) that a script may not touch.</summary>
        private static readonly HashSet<string> DeniedTypes = new(StringComparer.Ordinal)
        {
            "System.Environment", "System.AppDomain", "System.Activator", "System.GC", "System.Console", "System.Type",
            "System.Runtime.CompilerServices.Unsafe", "System.Threading.Tasks.Parallel", "System.Threading.Tasks.TaskFactory",
            "System.Threading.Tasks.TaskScheduler", "System.AppContext", "System.Delegate", "System.MulticastDelegate",
            "System.Buffers.ArrayPool`1",
            // PLINQ runs script code on pool threads.
            "System.Linq.ParallelEnumerable", "System.Linq.ParallelQuery", "System.Linq.ParallelQuery`1",
            // The guard and the compiler are for the host, not the script.
            "Omnipotent.Services.OmniTrader.Scripting.ScriptGuard", "Omnipotent.Services.OmniTrader.Scripting.ScriptCompiler",
        };

        private static readonly HashSet<string> DeniedMembers = new(StringComparer.Ordinal)
        {
            "System.Threading.Tasks.Task.Run", "System.Threading.Tasks.Task.Factory", "System.Threading.Tasks.Task.Delay",
            "System.Threading.Tasks.Task.Yield", "System.Object.GetType", "System.Threading.Tasks.Task.WaitAll", "System.Threading.Tasks.Task.Wait",
            // Wall-clock time differs between a backtest and live; strategies read the bar's Time.
            "System.DateTime.Now", "System.DateTime.UtcNow", "System.DateTime.Today", "System.DateTimeOffset.Now", "System.DateTimeOffset.UtcNow",
        };

        /// <summary>System.Threading types a script needs for signatures; everything else there is denied.</summary>
        private static readonly HashSet<string> AllowedThreadingTypes = new(StringComparer.Ordinal)
        {
            "System.Threading.CancellationToken"
        };

        private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(BuildReferences);

        private static IReadOnlyList<MetadataReference> BuildReferences()
        {
            var refs = new List<MetadataReference>();
            var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            foreach (var path in tpa)
            {
                string file = Path.GetFileNameWithoutExtension(path);
                if (file is "netstandard" or "mscorlib" || file.StartsWith("System.", StringComparison.Ordinal) || file == "System")
                {
                    try { refs.Add(MetadataReference.CreateFromFile(path)); } catch { }
                }
            }
            refs.Add(MetadataReference.CreateFromFile(typeof(TradingStrategy).Assembly.Location));
            return refs;
        }

        public static ScriptCompileResult Compile(string source, string assemblyName)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var diagnostics = new List<StudioDiagnostic>();
            if (string.IsNullOrWhiteSpace(source))
                return Fail(diagnostics, "The script is empty.", sw);
            if (source.Length > 200_000)
                return Fail(diagnostics, "The script is larger than 200 KB.", sw);

            var parse = new CSharpParseOptions(LanguageVersion.Latest);
            var usings = CSharpSyntaxTree.ParseText(GlobalUsings, parse, path: "usings.cs");
            var tree = CSharpSyntaxTree.ParseText(source, parse, path: "strategy.cs");
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release, allowUnsafe: false,
                nullableContextOptions: NullableContextOptions.Disable);

            // 1. Compile what the author wrote, for honest line numbers.
            var compilation = CSharpCompilation.Create(assemblyName, new[] { usings, tree }, References.Value, options);
            foreach (var d in compilation.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Location.SourceTree == tree))
                diagnostics.Add(ToDiagnostic(d));
            if (diagnostics.Any(d => d.Severity == "error"))
                return new ScriptCompileResult { Success = false, Diagnostics = diagnostics, ElapsedMs = sw.Elapsed.TotalMilliseconds };

            // 2. Sandbox: walk the semantic model.
            var model = compilation.GetSemanticModel(tree);
            Inspect(tree, model, diagnostics);
            if (diagnostics.Any(d => d.Severity == "error"))
                return new ScriptCompileResult { Success = false, Diagnostics = diagnostics, ElapsedMs = sw.Elapsed.TotalMilliseconds };

            // 3. Guard injection, then the build that actually runs.
            var guarded = (CSharpSyntaxTree)CSharpSyntaxTree.Create((CSharpSyntaxNode)new GuardRewriter(model).Visit(tree.GetRoot()), parse, "strategy.cs");
            var final = CSharpCompilation.Create(assemblyName, new[] { usings, guarded }, References.Value, options);
            using var ms = new MemoryStream();
            var emit = final.Emit(ms);
            if (!emit.Success)
            {
                foreach (var d in emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                    diagnostics.Add(ToDiagnostic(d, internalError: true));
                return new ScriptCompileResult { Success = false, Diagnostics = diagnostics, ElapsedMs = sw.Elapsed.TotalMilliseconds };
            }

            ms.Position = 0;
            var context = new ScriptLoadContext(assemblyName);
            Assembly assembly;
            try { assembly = context.LoadFromStream(ms); }
            catch (Exception ex)
            {
                context.Unload();
                return Fail(diagnostics, "Load failed: " + ex.Message, sw);
            }

            var candidates = assembly.GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract && t.IsPublic && typeof(TradingStrategy).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
                .ToList();
            if (candidates.Count == 0)
            {
                context.Unload();
                return Fail(diagnostics, "No public, non-abstract class derives from ScriptStrategy, ScriptUniverseStrategy or TradingStrategy (with a parameterless constructor).", sw);
            }
            if (candidates.Count > 1)
                diagnostics.Add(new StudioDiagnostic { Severity = "info", Message = $"{candidates.Count} strategy classes found; using {candidates[0].Name}." });

            var type = candidates.OrderByDescending(t => t.GetCustomAttribute<TradingStrategyAttribute>() != null).First();
            var attr = type.GetCustomAttribute<TradingStrategyAttribute>();
            bool universe = typeof(ScriptUniverseStrategy).IsAssignableFrom(type) || (attr?.RequiresUniverse ?? false);
            return new ScriptCompileResult
            {
                Success = true,
                Diagnostics = diagnostics,
                StrategyType = type,
                DisplayName = attr?.Name,
                Description = attr?.Description,
                IsUniverse = universe,
                Context = context,
                ElapsedMs = sw.Elapsed.TotalMilliseconds
            };
        }

        private static ScriptCompileResult Fail(List<StudioDiagnostic> diagnostics, string message, System.Diagnostics.Stopwatch sw)
        {
            diagnostics.Add(new StudioDiagnostic { Message = message, Severity = "error" });
            return new ScriptCompileResult { Success = false, Diagnostics = diagnostics, ElapsedMs = sw.Elapsed.TotalMilliseconds };
        }

        private static StudioDiagnostic ToDiagnostic(Diagnostic d, bool internalError = false)
        {
            var span = d.Location.GetLineSpan();
            return new StudioDiagnostic
            {
                Message = internalError ? "Internal: " + d.GetMessage() : d.GetMessage(),
                Severity = d.Severity == DiagnosticSeverity.Error ? "error" : d.Severity == DiagnosticSeverity.Warning ? "warning" : "info",
                Line = span.StartLinePosition.Line + 1,
                Column = span.StartLinePosition.Character + 1,
                EndLine = span.EndLinePosition.Line + 1,
                EndColumn = span.EndLinePosition.Character + 1,
                Code = d.Id
            };
        }

        // ── sandbox ──────────────────────────────────────────────────────────────

        private static void Inspect(SyntaxTree tree, SemanticModel model, List<StudioDiagnostic> diagnostics)
        {
            var root = tree.GetRoot();
            var reported = new HashSet<(int, string)>();

            void Deny(SyntaxNode node, string message)
            {
                var span = node.GetLocation().GetLineSpan();
                if (!reported.Add((span.StartLinePosition.Line, message))) return;
                diagnostics.Add(new StudioDiagnostic
                {
                    Message = message, Severity = "error", Code = "SANDBOX",
                    Line = span.StartLinePosition.Line + 1, Column = span.StartLinePosition.Character + 1,
                    EndLine = span.EndLinePosition.Line + 1, EndColumn = span.EndLinePosition.Character + 1
                });
            }

            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case GotoStatementSyntax: Deny(node, "goto is not allowed."); continue;
                    case UnsafeStatementSyntax or FixedStatementSyntax: Deny(node, "unsafe code is not allowed."); continue;
                    case StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax: Deny(node, "stackalloc is not allowed."); continue;
                    case DestructorDeclarationSyntax: Deny(node, "Finalizers are not allowed."); continue;
                    case ConstructorDeclarationSyntax ctor when ctor.Modifiers.Any(SyntaxKind.StaticKeyword): Deny(node, "Static constructors are not allowed."); continue;
                    case MethodDeclarationSyntax m when m.Modifiers.Any(SyntaxKind.ExternKeyword): Deny(node, "extern methods are not allowed."); continue;
                    case AttributeSyntax attr when attr.Name.ToString().Contains("DllImport") || attr.Name.ToString().Contains("LibraryImport"): Deny(node, "Native interop is not allowed."); continue;
                    // These build a script object with no `new` for the guard to sit on, so one inside a
                    // constructor initializer could recurse unchecked (see GuardRewriter).
                    case CollectionExpressionSyntax or InterpolatedStringExpressionSyntax or WithExpressionSyntax
                        when InConstructorInitializer(node) && IsScriptType(model.GetTypeInfo(node).ConvertedType, model):
                        Deny(node, "Build this object with new inside a constructor's this(...) or base(...) arguments.");
                        continue;
                    case ParameterSyntax p when p.Modifiers.Any(SyntaxKind.ParamsKeyword) && IsScriptType(model.GetDeclaredSymbol(p)?.Type, model):
                        Deny(node, "A params parameter must be an array or a framework collection, not a type the script declares.");
                        continue;
                    case UsingDirectiveSyntax u:
                    {
                        string ns = u.NamespaceOrType?.ToString() ?? "";
                        if (!IsAllowedNamespace(ns) && ns != "System") Deny(node, $"using {ns} is not allowed in a strategy.");
                        continue;
                    }
                }

                if (node is not (IdentifierNameSyntax or GenericNameSyntax or QualifiedNameSyntax or MemberAccessExpressionSyntax
                        or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or InvocationExpressionSyntax)) continue;

                ISymbol? symbol;
                try { symbol = model.GetSymbolInfo(node).Symbol ?? model.GetSymbolInfo(node).CandidateSymbols.FirstOrDefault(); }
                catch { continue; }
                if (symbol == null) continue;

                if (node is IdentifierNameSyntax id && id.IsVar) continue;
                if (symbol.Kind == SymbolKind.DynamicType) { Deny(node, "dynamic is not allowed."); continue; }
                if (symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol) continue;

                // Members declared by the script itself are always fine.
                if (symbol.ContainingAssembly is { } asm && SymbolEqualityComparer.Default.Equals(asm, model.Compilation.Assembly)) continue;
                if (symbol is INamedTypeSymbol self && self.ContainingAssembly != null && SymbolEqualityComparer.Default.Equals(self.ContainingAssembly, model.Compilation.Assembly)) continue;

                var reason = Check(symbol);
                if (reason != null) Deny(node, reason);
            }
        }

        private static bool InConstructorInitializer(SyntaxNode node)
            => node.Ancestors().Any(a => a is ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax);

        private static bool IsScriptType(ITypeSymbol? type, SemanticModel model)
            => type is INamedTypeSymbol { ContainingAssembly: { } asm } && SymbolEqualityComparer.Default.Equals(asm, model.Compilation.Assembly);

        private static string? Check(ISymbol symbol)
        {
            if (symbol is INamespaceSymbol ns)
            {
                string name = ns.ToDisplayString();
                return name.Length == 0 || name == "System" || IsAllowedNamespace(name) || "Omnipotent.Services.OmniTrader".StartsWith(name, StringComparison.Ordinal)
                    || "System.Collections.Generic".StartsWith(name, StringComparison.Ordinal) || "System.Threading.Tasks".StartsWith(name, StringComparison.Ordinal)
                    ? null : $"{name} is not available to strategies.";
            }

            var type = symbol as ITypeSymbol ?? symbol.ContainingType;
            if (type is IArrayTypeSymbol array) type = array.ElementType;
            if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return "Pointers are not allowed.";
            if (type == null) return null;
            if (type is ITypeParameterSymbol) return null;

            string typeName = Definition(type);
            if (DeniedTypes.Contains(typeName)) return $"{type.ToDisplayString()} is not available to strategies.";
            if (symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol)
            {
                string member = $"{typeName}.{symbol.Name}";
                if (DeniedMembers.Contains(member))
                    return member.StartsWith("System.DateTime", StringComparison.Ordinal)
                        ? $"{symbol.ContainingType?.Name}.{symbol.Name} reads the wall clock; use Time (the bar's timestamp)."
                        : $"{symbol.ContainingType?.Name}.{symbol.Name} is not available to strategies.";

                // An allowed member must not hand back a Type, a reflection object or an expression tree
                // (Exception.TargetSite returns a MethodBase), or the script reaches Invoke without naming it.
                var returned = symbol switch { IMethodSymbol m => m.ReturnType, IPropertySymbol p => p.Type, IFieldSymbol f => f.Type, _ => null };
                if (returned != null && IsReflective(returned))
                    return $"{symbol.ContainingType?.Name}.{symbol.Name} returns {returned.ToDisplayString()}, which is not available to strategies.";
            }

            string nsName = type.ContainingNamespace?.ToDisplayString() ?? "";
            if (nsName == "System")
            {
                // Root System types are fine except the denied ones above (and anything delegate-to-pointer).
                return null;
            }
            if (nsName == "System.Threading" && AllowedThreadingTypes.Contains(typeName)) return null;
            if (IsAllowedNamespace(nsName)) return null;
            if (nsName.Length == 0) return null;
            return $"{type.ToDisplayString()} ({nsName}) is not available to strategies.";
        }

        private static string Definition(ITypeSymbol type)
        {
            var original = type.OriginalDefinition;
            string ns = original.ContainingNamespace?.ToDisplayString() ?? "";
            string name = original.MetadataName;
            var outer = original.ContainingType;
            while (outer != null) { name = outer.MetadataName + "+" + name; outer = outer.ContainingType; }
            return ns.Length == 0 ? name : ns + "." + name;
        }

        private static bool IsAllowedNamespace(string ns)
            => AllowedNamespaces.Contains(ns) || AllowedPrefixes.Any(a => ns == a || ns.StartsWith(a + ".", StringComparison.Ordinal));

        private static bool IsReflective(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol array) return IsReflective(array.ElementType);
            if (type is ITypeParameterSymbol) return false;
            if (Definition(type) is "System.Type" or "System.Delegate" or "System.MulticastDelegate") return true;
            string ns = type.ContainingNamespace?.ToDisplayString() ?? "";
            if (ReflectiveNamespaces.Any(r => ns == r || ns.StartsWith(r + ".", StringComparison.Ordinal))) return true;
            return type is INamedTypeSymbol named && named.TypeArguments.Any(IsReflective);
        }

        // ── guard injection ──────────────────────────────────────────────────────

        /// <summary>
        /// Bounds every loop and every way script code can call itself. A StackOverflowException cannot be
        /// caught and ends the whole process, so every body the script declares starts with a check:
        /// methods, local functions, constructors, accessors, operators and lambdas take a depth scope;
        /// async and iterator bodies (which resume later, maybe on another thread), field initializers and
        /// the objects built in `: this(...)` and `: base(...)` arguments (both run before any constructor
        /// body) take the stateless stack probe.
        /// </summary>
        private sealed class GuardRewriter : CSharpSyntaxRewriter
        {
            private const string Guard = "global::Omnipotent.Services.OmniTrader.Scripting.ScriptGuard";
            private readonly SemanticModel model;

            /// <summary>Inside the arguments of a constructor initializer, outside any lambda in them.</summary>
            private bool inConstructorInitializer;

            public GuardRewriter(SemanticModel model) => this.model = model;

            private static StatementSyntax Tick() => SyntaxFactory.ParseStatement($"{Guard}.Tick();");
            private static StatementSyntax Enter() => SyntaxFactory.ParseStatement($"using var __omniGuard = {Guard}.Enter();");
            private static StatementSyntax Probe() => SyntaxFactory.ParseStatement($"{Guard}.Probe();");

            private static StatementSyntax WithTick(StatementSyntax body)
            {
                var block = body as BlockSyntax ?? SyntaxFactory.Block(body);
                return block.WithStatements(block.Statements.Insert(0, Tick()));
            }

            private static BlockSyntax Prepend(BlockSyntax body, StatementSyntax first) => body.WithStatements(body.Statements.Insert(0, first));

            /// <summary>An expression body as a block that checks first.</summary>
            private static BlockSyntax Guarded(ExpressionSyntax expr, bool returns, StatementSyntax first)
            {
                StatementSyntax stmt = expr is ThrowExpressionSyntax t ? SyntaxFactory.ThrowStatement(t.Expression)
                    : returns ? SyntaxFactory.ReturnStatement(expr)
                    : SyntaxFactory.ExpressionStatement(expr);
                return SyntaxFactory.Block(first, stmt);
            }

            /// <summary>Whether an expression body is the value returned (not void, nor an async Task/ValueTask).</summary>
            private static bool Returns(IMethodSymbol? method)
                => method != null && !method.ReturnsVoid && (!method.IsAsync || method.ReturnType is INamedTypeSymbol { IsGenericType: true });

            private static bool IsAsync(SyntaxTokenList modifiers) => modifiers.Any(SyntaxKind.AsyncKeyword);
            private static bool ContainsYield(SyntaxNode node) => node.DescendantNodes().OfType<YieldStatementSyntax>().Any();

            public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
            {
                var visited = (ForStatementSyntax)base.VisitForStatement(node)!;
                return visited.WithStatement(WithTick(visited.Statement));
            }

            public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
            {
                var visited = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
                return visited.WithStatement(WithTick(visited.Statement));
            }

            public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
            {
                var visited = (DoStatementSyntax)base.VisitDoStatement(node)!;
                return visited.WithStatement(WithTick(visited.Statement));
            }

            public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
            {
                var visited = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
                return visited.WithStatement(WithTick(visited.Statement));
            }

            public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
            {
                var visited = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!;
                return visited.WithStatement(WithTick(visited.Statement));
            }

            public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
                if (visited.Body == null && visited.ExpressionBody == null) return visited;
                var first = IsAsync(visited.Modifiers) || ContainsYield(visited) ? Probe() : Enter();
                if (visited.Body != null) return visited.WithBody(Prepend(visited.Body, first));
                var body = Guarded(visited.ExpressionBody!.Expression, Returns(model.GetDeclaredSymbol(node)), first);
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body);
            }

            public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
            {
                var visited = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
                if (visited.Body == null && visited.ExpressionBody == null) return visited;
                var first = IsAsync(visited.Modifiers) || ContainsYield(visited) ? Probe() : Enter();
                if (visited.Body != null) return visited.WithBody(Prepend(visited.Body, first));
                var body = Guarded(visited.ExpressionBody!.Expression, Returns(model.GetDeclaredSymbol(node) as IMethodSymbol), first);
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body);
            }

            public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
            {
                var visited = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
                if (visited.Body != null) return visited.WithBody(Prepend(visited.Body, Enter()));
                if (visited.ExpressionBody == null) return visited;
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithBody(Guarded(visited.ExpressionBody.Expression, false, Enter()));
            }

            // `: this(new Node())` runs before the body's guard, so a constructor could build its own type
            // for ever there. Everything else those arguments can call is guarded in its own body.
            public override SyntaxNode? VisitConstructorInitializer(ConstructorInitializerSyntax node)
                => InInitializer(true, () => base.VisitConstructorInitializer(node));

            public override SyntaxNode? VisitPrimaryConstructorBaseType(PrimaryConstructorBaseTypeSyntax node)
                => InInitializer(true, () => base.VisitPrimaryConstructorBaseType(node));

            private T InInitializer<T>(bool inside, Func<T> visit)
            {
                bool outer = inConstructorInitializer;
                inConstructorInitializer = inside;
                try { return visit(); }
                finally { inConstructorInitializer = outer; }
            }

            public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
                => ProbedCreation((ExpressionSyntax)base.VisitObjectCreationExpression(node)!);

            public override SyntaxNode? VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
            {
                var visited = (ImplicitObjectCreationExpressionSyntax)base.VisitImplicitObjectCreationExpression(node)!;
                if (!inConstructorInitializer || model.GetTypeInfo(node).Type is not { } type) return visited;
                // `new()` takes its type from the argument it fills, which the conditional would hide.
                return ProbedCreation(SyntaxFactory.ObjectCreationExpression(
                    SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).WithLeadingTrivia(SyntaxFactory.Space),
                    visited.ArgumentList, visited.Initializer));
            }

            private ExpressionSyntax ProbedCreation(ExpressionSyntax creation)
                => !inConstructorInitializer ? creation
                    : SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(
                        SyntaxFactory.ParseExpression($"{Guard}.Probe() "), creation, SyntaxFactory.ParseExpression(" throw null")));

            public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node)
            {
                var visited = (OperatorDeclarationSyntax)base.VisitOperatorDeclaration(node)!;
                if (visited.Body != null) return visited.WithBody(Prepend(visited.Body, Enter()));
                if (visited.ExpressionBody == null) return visited;
                var body = Guarded(visited.ExpressionBody.Expression, Returns(model.GetDeclaredSymbol(node)), Enter());
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body);
            }

            public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node)
            {
                var visited = (ConversionOperatorDeclarationSyntax)base.VisitConversionOperatorDeclaration(node)!;
                if (visited.Body != null) return visited.WithBody(Prepend(visited.Body, Enter()));
                if (visited.ExpressionBody == null) return visited;
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithBody(Guarded(visited.ExpressionBody.Expression, true, Enter()));
            }

            // get/set/init/add/remove with a body; auto-accessors have none and run no script code.
            public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node)
            {
                var visited = (AccessorDeclarationSyntax)base.VisitAccessorDeclaration(node)!;
                if (visited.Body == null && visited.ExpressionBody == null) return visited;
                var first = ContainsYield(visited) ? Probe() : Enter();
                if (visited.Body != null) return visited.WithBody(Prepend(visited.Body, first));
                var body = Guarded(visited.ExpressionBody!.Expression, Returns(model.GetDeclaredSymbol(node) as IMethodSymbol), first);
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body);
            }

            // `double Edge => Edge * 0.5;` becomes `double Edge { get { Enter(); return Edge * 0.5; } }`.
            public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
            {
                var visited = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node)!;
                if (visited.ExpressionBody == null) return visited;
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithAccessorList(GetOnly(visited.ExpressionBody.Expression));
            }

            public override SyntaxNode? VisitIndexerDeclaration(IndexerDeclarationSyntax node)
            {
                var visited = (IndexerDeclarationSyntax)base.VisitIndexerDeclaration(node)!;
                if (visited.ExpressionBody == null) return visited;
                return visited.WithExpressionBody(null).WithSemicolonToken(default).WithAccessorList(GetOnly(visited.ExpressionBody.Expression));
            }

            private static AccessorListSyntax GetOnly(ExpressionSyntax expr)
                => SyntaxFactory.AccessorList(SyntaxFactory.SingletonList(
                    SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration, Guarded(expr, true, Enter()))));

            public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
                => GuardFunction(node, (AnonymousFunctionExpressionSyntax)InInitializer(false, () => base.VisitParenthesizedLambdaExpression(node))!);

            public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
                => GuardFunction(node, (AnonymousFunctionExpressionSyntax)InInitializer(false, () => base.VisitSimpleLambdaExpression(node))!);

            public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
                => GuardFunction(node, (AnonymousFunctionExpressionSyntax)InInitializer(false, () => base.VisitAnonymousMethodExpression(node))!);

            private SyntaxNode GuardFunction(AnonymousFunctionExpressionSyntax original, AnonymousFunctionExpressionSyntax visited)
            {
                // A lambda converted to an expression tree must stay an expression; it is data, not a call.
                if (model.GetTypeInfo(original).ConvertedType is { } target
                    && target.ContainingNamespace?.ToDisplayString() == "System.Linq.Expressions") return visited;
                var first = IsAsync(visited.Modifiers) ? Probe() : Enter();
                if (visited.Block != null) return visited.WithBlock(Prepend(visited.Block, first));
                if (visited.ExpressionBody == null || model.GetSymbolInfo(original).Symbol is not IMethodSymbol method) return visited;
                return visited.WithExpressionBody(null).WithBlock(Guarded(visited.ExpressionBody, Returns(method), first));
            }

            // Field and property initializers run before any constructor body, so a class whose initializer
            // builds another script object (that builds this one) recursed with nothing in the way.
            public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
                => WithInitializerProbe((TypeDeclarationSyntax)base.VisitClassDeclaration(node)!);

            public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
                => WithInitializerProbe((TypeDeclarationSyntax)base.VisitStructDeclaration(node)!);

            public override SyntaxNode? VisitRecordDeclaration(RecordDeclarationSyntax node)
                => WithInitializerProbe((TypeDeclarationSyntax)base.VisitRecordDeclaration(node)!);

            private static TypeDeclarationSyntax WithInitializerProbe(TypeDeclarationSyntax type)
            {
                bool initializes = type.Members.Any(m => m switch
                {
                    FieldDeclarationSyntax f => !f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword)
                        && f.Declaration.Variables.Any(v => v.Initializer != null),
                    PropertyDeclarationSyntax p => !p.Modifiers.Any(SyntaxKind.StaticKeyword) && p.Initializer != null,
                    _ => false,
                });
                if (!initializes) return type;
                var probe = SyntaxFactory.ParseMemberDeclaration($"private readonly bool __omniProbe = {Guard}.Probe();")!;
                return type.WithMembers(type.Members.Insert(0, probe));
            }
        }
    }
}
