using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     Keeps the core selection (<c>TestCategory!=OsSpecific</c>) the same set of tests on every operating system:
///     a test carries an <see cref="OSConditionAttribute" /> exactly when it carries the category
///     <see cref="OsSpecific" />. See docs/quality-gates.md, "Core and operating-system selections".
/// </summary>
/// <remarks>
///     Attributes are read from the test method and from the class that runs it, each through its own inheritance
///     rule, as MSTest reads them: a category on a base test class reaches the tests its derived classes inherit,
///     an <see cref="OSConditionAttribute" /> on a base test class does not.
/// </remarks>
[TestClass]
public class OsSpecificCategoryGuardTests
{
    const string OsSpecific = "OsSpecific";

    /// <summary>The only types the assembly scan leaves out: the deliberate violations the negative control needs.</summary>
    static readonly Type[] ViolationFixtures =
    [
        typeof(ConditionWithoutCategoryFixture),
        typeof(CategoryWithoutConditionFixture),
        typeof(ClassConditionWithoutCategoryFixture),
        typeof(ClassCategoryWithoutConditionFixture),
        typeof(InheritedConditionWithoutCategoryFixture)
    ];

    [TestMethod]
    public void EveryTestWithAnOperatingSystemCondition_IsInTheOsSpecificCategory()
    {
        var tests = AssemblyTests();

        Assert.Contains(HasOperatingSystemCondition, tests, "the scan must reach conditioned tests, or the reflection matched nothing");
        var offenders = ConditionedWithoutCategory(tests);
        Assert.IsEmpty(offenders,
            "These tests carry [OSCondition] without [TestCategory(\"OsSpecific\")]:" + Describe(offenders));
    }

    [TestMethod]
    public void EveryTestInTheOsSpecificCategory_HasAnOperatingSystemCondition()
    {
        var tests = AssemblyTests();

        Assert.Contains(IsInOsSpecificCategory, tests, "the scan must reach categorized tests, or the reflection matched nothing");
        var offenders = CategorizedWithoutCondition(tests);
        Assert.IsEmpty(offenders,
            "These tests carry [TestCategory(\"OsSpecific\")] without [OSCondition]:" + Describe(offenders));
    }

    /// <summary>Negative control: the same rule functions report each fixture and accept the marked and core ones.</summary>
    [TestMethod]
    public void TheRules_ReportEveryViolationFixtureAndAcceptMarkedAndCoreTests()
    {
        var tests = TestsOf([.. ViolationFixtures, typeof(MarkedFixture), typeof(ClassMarkedFixture), typeof(CoreFixture)]);

        Assert.AreSequenceEqual(
        [
            Name(typeof(ConditionWithoutCategoryFixture)),
            Name(typeof(ClassConditionWithoutCategoryFixture)),
            Name(typeof(InheritedConditionWithoutCategoryFixture))
        ], ConditionedWithoutCategory(tests));
        Assert.AreSequenceEqual(
        [
            Name(typeof(CategoryWithoutConditionFixture)),
            Name(typeof(ClassCategoryWithoutConditionFixture))
        ], CategorizedWithoutCondition(tests));

        static string Name(Type fixture) => $"{fixture.FullName}.Test";
    }

    static List<TestCase> AssemblyTests() =>
        TestsOf(typeof(OsSpecificCategoryGuardTests).Assembly.GetTypes().Except(ViolationFixtures));

    /// <summary>
    ///     Every method, inherited ones included, that carries <see cref="TestMethodAttribute" /> or a subclass. An
    ///     abstract base is read on its own as well as through each class that derives from it.
    /// </summary>
    static List<TestCase> TestsOf(IEnumerable<Type> types) =>
        [.. types.SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(method => method.IsDefined(typeof(TestMethodAttribute), inherit: true))
            .Select(method => new TestCase(type, method)))];

    internal static List<string> ConditionedWithoutCategory(IEnumerable<TestCase> tests) =>
        [.. tests.Where(test => HasOperatingSystemCondition(test) && !IsInOsSpecificCategory(test)).Select(test => test.Name)];

    internal static List<string> CategorizedWithoutCondition(IEnumerable<TestCase> tests) =>
        [.. tests.Where(test => IsInOsSpecificCategory(test) && !HasOperatingSystemCondition(test)).Select(test => test.Name)];

    static bool HasOperatingSystemCondition(TestCase test) => test.Attributes<OSConditionAttribute>().Any();

    static bool IsInOsSpecificCategory(TestCase test) =>
        test.Attributes<TestCategoryBaseAttribute>()
            .Any(category => category.TestCategories.Contains(OsSpecific, StringComparer.OrdinalIgnoreCase));

    static string Describe(IEnumerable<string> offenders) =>
        Environment.NewLine + string.Join(Environment.NewLine, offenders);

    internal sealed record TestCase(Type Class, MethodInfo Method)
    {
        public string Name => $"{Class.FullName}.{Method.Name}";

        public IEnumerable<TAttribute> Attributes<TAttribute>() where TAttribute : Attribute =>
            Method.GetCustomAttributes<TAttribute>(inherit: true).Concat(Class.GetCustomAttributes<TAttribute>(inherit: true));
    }

    // The fixtures are abstract, so MSTest never runs their methods.

    public abstract class ConditionWithoutCategoryFixture
    {
        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public void Test()
        {
        }
    }

    public abstract class InheritedConditionWithoutCategoryFixture : ConditionWithoutCategoryFixture;

    public abstract class CategoryWithoutConditionFixture
    {
        [TestMethod]
        [TestCategory(OsSpecific)]
        public void Test()
        {
        }
    }

    [TestClass]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public abstract class ClassConditionWithoutCategoryFixture
    {
        [TestMethod]
        public void Test()
        {
        }
    }

    [TestClass]
    [TestCategory(OsSpecific)]
    public abstract class ClassCategoryWithoutConditionFixture
    {
        [TestMethod]
        public void Test()
        {
        }
    }

    public abstract class MarkedFixture
    {
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [TestCategory(OsSpecific)]
        public void Test()
        {
        }
    }

    [TestClass]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory(OsSpecific)]
    public abstract class ClassMarkedFixture
    {
        [TestMethod]
        public void Test()
        {
        }
    }

    public abstract class CoreFixture
    {
        [TestMethod]
        public void Test()
        {
        }
    }
}
