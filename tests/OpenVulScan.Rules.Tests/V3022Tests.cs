using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace OpenVulScan.Tests;

public class V3022Tests
{
    private static CSharpCompilation CreateTestCompilation(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            new[] { tree },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation;
    }

    [Fact]
    public void LiteralTrueDetected()
    {
        var source = @"
class C
{
    void M()
    {
        if (true) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void LiteralFalseDetected()
    {
        var source = @"
class C
{
    void M()
    {
        if (false) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always false", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void KnownConstantVariableEqualsDetected()
    {
        var source = @"
class C
{
    void M()
    {
        int x = 5;
        if (x == 5) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void KnownConstantVariableNotEqualsDetected()
    {
        var source = @"
class C
{
    void M()
    {
        int x = 5;
        if (x != 3) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void KnownConstantBoolVariableDetected()
    {
        var source = @"
class C
{
    void M()
    {
        bool b = true;
        if (b) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        // Only the condition 'b' in 'if (b)' should be reported
        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownVariableNotDetected()
    {
        var source = @"
class C
{
    void M(int x)
    {
        if (x == 5) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void WhileWithKnownConstantDetected()
    {
        var source = @"
class C
{
    void M()
    {
        int x = 10;
        while (x > 5) { break; }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void NegatedKnownConstantDetected()
    {
        var source = @"
class C
{
    void M()
    {
        bool b = false;
        if (!b) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        // CFG lowers !b to b with swapped branches; we detect b as always false
        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always false", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// Regression test for a crash caused by <c>NotSupportedException</c> escaping
    /// <see cref="ConstantSsaEvaluator"/> when evaluating bitwise operations on
    /// narrow integer types (e.g. <c>short | int</c>). V3022 must not throw; it
    /// should simply produce no diagnostic because the result is not a compile-time
    /// constant bool.
    /// </summary>
    [Fact]
    public void DoesNotCrashOnShortBitwiseOr()
    {
        var source = @"
class C
{
    void M()
    {
        short s = 1;
        if ((s | 2) != 0) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        // Must not throw — that was the regression. The short literal is stored as int
        // by the Roslyn constant evaluator, so BitwiseOr succeeds and (1|2)!=0 folds to
        // always-true. Either outcome (diagnostic or no diagnostic) is acceptable here;
        // what matters is that no NotSupportedException escapes the evaluator.
        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.NotNull(diagnostics);
    }

    /// <summary>
    /// Capture conservativeness (ovs-tr6): the ternary's flow capture carries a
    /// different constant in each arm, so the phi join must yield an unknown
    /// value — <c>x == 5</c> is neither always true nor always false.
    /// </summary>
    [Fact]
    public void TernaryWithDifferentConstantArmsProducesNoDiagnostic()
    {
        var source = @"
class C
{
    void M(bool c)
    {
        var x = c ? 5 : 6;
        if (x == 5) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Empty(diagnostics);
    }

    /// <summary>
    /// Path-sensitive narrowing (ovs-tr6, <see cref="ConstantSsaEdgeRefiner"/>): an
    /// equality guard narrows the parameter to a known constant on the then-edge, so a
    /// nested re-test of the same equality folds to always-true. Without the edge refiner
    /// the parameter stays unknown and neither condition is reported.
    /// </summary>
    [Fact]
    public void NestedEqualityGuardFoldsInnerCondition()
    {
        var source = @"
class C
{
    void M(int x)
    {
        if (x == 5)
        {
            if (x == 5) { }
        }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        // Outer `x == 5` is unknown (x is a parameter); only the inner re-test folds.
        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// Meet conservativeness (ovs-tr6): the outer guard is always false (x is 7), so its
    /// then-branch is infeasible. The solver still visits that block, so the edge refiner
    /// must meet x to ⊥ — not overwrite it with Const(5) — to keep the dead inner
    /// `x == 5` from being mis-reported as always true. Only the outer always-false fires.
    /// </summary>
    [Fact]
    public void ContradictoryGuardDoesNotDoubleReport()
    {
        var source = @"
class C
{
    void M()
    {
        int x = 7;
        if (x == 5)
        {
            if (x == 5) { }
        }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always false", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// Assignment-as-expression precision (ovs-tr6): the value of <c>(x = 42)</c> is 42, so
    /// <c>z</c> binds the constant flowing through the nested assignment. Without the
    /// <see cref="ISimpleAssignmentOperation"/> case in the SSA evaluator, <c>z</c> degrades
    /// to ⊤ and the always-true condition is missed.
    /// </summary>
    [Fact]
    public void NestedAssignmentExpressionPropagatesConstant()
    {
        var source = @"
class C
{
    void M()
    {
        int x;
        int z = (x = 42);
        if (z == 42) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        Assert.Single(diagnostics);
        Assert.Equal("V3022", diagnostics[0].Id);
        Assert.Contains("always true", diagnostics[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void CrossBranchInvariantDetected()
    {
        var source = @"
class C
{
    void M(bool c)
    {
        int x = 5;
        if (c)
        {
            x = 5;
        }
        if (x == 5) { }
    }
}";
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        var diagnostics = dispatcher.Run(CancellationToken.None);

        // x is 5 on both paths into the join; the φ-join is Const(5), so
        // `x == 5` is always true. Requires φ-results to be visible to rules.
        Assert.Contains(diagnostics, d =>
            d.Id == "V3022" &&
            d.GetMessage(CultureInfo.InvariantCulture).Contains("always true", StringComparison.Ordinal));
    }

    // ovs-0td: the folded constant must keep the operand types C# uses, otherwise the
    // message states the opposite of what the program does.
    [Theory]
    [InlineData("long x = 5; if (x == 5L) { }", "true")]
    [InlineData("double d = 1; if (d / 2 == 0) { }", "false")]
    [InlineData("char c = 'a'; if (c == 97) { }", "true")]
    [InlineData("int i = 5; long l = i; if (l == 5L) { }", "true")]
    public void NumericConversionsKeepThePolarity(string body, string expected)
    {
        var messages = Messages("class C { void M() { " + body + " } }");

        Assert.Equal(["Expression is always " + expected], messages);
    }

    [Theory]
    // `(int)d` truncates: a raw 2.7 compared with 2 would claim "always false".
    [InlineData("class C { void M() { double d = 2.7; int i = (int)d; if (i == 2) { } } }")]
    // `_count++` writes the field: the 0 assigned before it is no longer its value.
    [InlineData("class C { int _count; void M() { _count = 0; _count++; if (_count == 1) { } } }")]
    public void UnmodelledValuesAreNotReportedWithTheWrongPolarity(string source)
    {
        Assert.Empty(Messages(source));
    }

    // ovs-0td review: folding must follow C# semantics, or give up.
    [Theory]
    [InlineData("class C { void M() { double x = 0; if (x / x != x / x) { } } }", "true")]
    [InlineData("class C { void M() { double x = 0; if (x / x == x / x) { } } }", "false")]
    [InlineData("class C { void M() { long? x = 5; if (x == 5) { } } }", "true")]
    [InlineData("class C { void M(char c) { if (c == 'a') { if (c == 'b') { } } } }", "false")]
    // The edge `c == 97` compares in int; c holds the char 97 converts back to, not the int 97.
    [InlineData("class C { void M(char c) { if (c == 97) { if (c == 'a') { } } } }", "true")]
    [InlineData("class C { void M(byte b) { if (b == 1) { if (b == 2) { } } } }", "false")]
    [InlineData("class C { void M(long? x) { if (x == 5) { if (x == 5L) { } } } }", "true")]
    public void FoldsWithCSharpSemantics(string source, string expected)
    {
        Assert.Equal(["Expression is always " + expected], Messages(source));
    }

    [Theory]
    // Enum arithmetic on a byte-backed enum: no string concatenation fallback.
    [InlineData("enum B : byte { X, Y } class C { void M() { B b = 0; if (b + 1 == (B)1) { } } }")]
    // Overflow: decimal throws, int.MinValue / -1 throws; neither may abort the analysis.
    [InlineData("class C { void M() { decimal m = 79228162514264337593543950335m; if (m + 1 > 0) { } } }")]
    [InlineData("class C { void M() { int a = 2147483647; if ((-a - 1) / -1 > 0) { } } }")]
    // checked arithmetic throws where the unchecked fold wraps.
    [InlineData("class C { void M() { uint u = 0; if (checked(u - 1) > 0) { } } }")]
    // nint is 64-bit on 64-bit hosts: folding it as int wraps too early.
    [InlineData("class C { void M() { nint n = 2147483647; if (n + 1 > 0) { } } }")]
    // Writes through ref/out arguments and deconstruction.
    [InlineData("class C { void M(string s) { int x = 0; int.TryParse(s, out x); if (x == 0) { } } }")]
    [InlineData("class C { int _n; void M() { _n = 0; System.Threading.Interlocked.Increment(ref _n); if (_n == 1) { } } }")]
    [InlineData("class C { static void Inc(ref int v) => v++; void M() { int x = 0; Inc(ref x); if (x == 0) { } } }")]
    [InlineData("class C { void M() { int x = 0; (x, _) = (5, 0); if (x == 0) { } } }")]
    // 70000 is no char: the equal edge cannot narrow c.
    [InlineData("class C { void M(char c) { if (c == 70000) { if (c == 'a') { } } } }")]
    // A user-defined operator == says nothing about the operand's value.
    [InlineData("struct S { public static bool operator ==(S a, int b) => true; public static bool operator !=(S a, int b) => false; public override bool Equals(object o) => true; public override int GetHashCode() => 0; } class C { void M(S s) { if (s == 5) { if (s == 6) { } } } }")]
    public void UnfoldableValuesAreNotReported(string source)
    {
        Assert.Empty(Messages(source));
    }

    // ovs-huk: a lambda or local function may run at any later call, so what it writes has no
    // known value in the enclosing method.
    [Theory]
    [InlineData("using System; class C { void M() { int x = 0; Action a = () => x = 1; a(); if (x == 0) { } } }")]
    [InlineData("class C { void M() { int x = 0; void Set() => x = 1; Set(); if (x == 0) { } } }")]
    [InlineData("using System; class C { int _n; void M() { _n = 0; Action a = () => _n = 1; a(); if (_n == 0) { } } }")]
    [InlineData("using System.Collections.Generic; class C { void M(List<int> items) { var changed = false; items.ForEach(i => { changed = true; }); if (changed) { } } }")]
    [InlineData("using System; class C { event EventHandler E; void M() { var raised = false; E += (s, e) => raised = true; E(this, EventArgs.Empty); if (raised) { } } }")]
    [InlineData("using System; class C { void M() { int n = 0; Action a = () => n++; a(); if (n == 0) { } } }")]
    [InlineData("using System; class C { void M() { int x = 0; Action a = delegate { x += 1; }; a(); if (x == 0) { } } }")]
    [InlineData("using System; class C { void M() { int x = 0; Action a = () => { Action b = () => x = 1; b(); }; a(); if (x == 0) { } } }")]
    [InlineData("using System; class C { static void Inc(ref int v) => v++; void M() { int x = 0; Action a = () => Inc(ref x); a(); if (x == 0) { } } }")]
    [InlineData("using System; class C { void M() { int x = 0; Action a = () => (x, _) = (1, 0); a(); if (x == 0) { } } }")]
    public void LambdaAndLocalFunctionWritesAreSeen(string source)
    {
        Assert.Empty(Messages(source));
    }

    [Theory]
    // Reading a captured variable, or writing another one, leaves the constant known.
    [InlineData("using System; class C { void M() { int x = 0; Func<int> f = () => x; f(); if (x == 0) { } } }")]
    [InlineData("using System; class C { void M() { int x = 0; int y = 0; Action a = () => y = 1; a(); if (x == 0) { } } }")]
    // The lambda's own local shadows nothing in the enclosing method.
    [InlineData("using System; class C { void M() { int x = 0; Action a = () => { int z = 1; z++; }; a(); if (x == 0) { } } }")]
    public void LambdaReadsAndUnrelatedWritesKeepTheConstant(string source)
    {
        Assert.Equal(["Expression is always true"], Messages(source));
    }

    [Fact]
    public void EqualityEdgeKeepsTheVariableType()
    {
        var messages = Messages("class C { void M(long x) { if (x == 5) { if (x == 5L) { } } } }");

        Assert.Equal(["Expression is always true"], messages);
    }

    private static string[] Messages(string source)
    {
        var compilation = CreateTestCompilation(source);
        var rule = new V3022AlwaysTrueFalse();
        var dispatcher = new DataFlowRuleDispatcher<ImmutableDictionary<SsaId, ConstantLatticeValue>>(new[] { rule }, compilation);

        return dispatcher.Run(CancellationToken.None)
            .Where(d => d.Id == "V3022")
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
            .ToArray();
    }
}
