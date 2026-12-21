using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Style.DSL.Tests;

public class StyleParserSequenceTests
{
    [Test]
    public void SpaceSeparatedValues_ParseAsOneArray()
    {
        var sheet = StyleParser.Parse("""
                                      class row {
                                          transition = { fill = 150ms ease; scale = 200ms cubic-bezier(0.2, 0.7, 0.3, 1) 50ms; }
                                      }
                                      """);
        var transition = (BlockValue)sheet.Classes["row"]["transition"];
        var fill = (ArrayValue)transition.Properties["fill"];
        var scale = (ArrayValue)transition.Properties["scale"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fill.Values, Has.Count.EqualTo(2));
            Assert.That(fill.Values[0], Is.EqualTo(new NumberValue(150, "ms")));
            Assert.That(fill.Values[1], Is.EqualTo(new StringValue("ease")));
            Assert.That(scale.Values, Has.Count.EqualTo(3));
            var curve = (FunctionValue)scale.Values[1];
            Assert.That(curve.Name, Is.EqualTo("cubic-bezier"));
            Assert.That(curve.Arguments.Cast<NumberValue>().Select(number => number.Value), Is.EqualTo(new[] { 0.2f, 0.7f, 0.3f, 1f }));
            Assert.That(scale.Values[2], Is.EqualTo(new NumberValue(50, "ms")));
        }
    }

    [Test]
    public void ASingleValue_StaysASingleValue()
    {
        var sheet = StyleParser.Parse("class a { padding = 5px; }");
        Assert.That(sheet.Classes["a"]["padding"], Is.EqualTo(new NumberValue(5, "px")));
    }

    [Test]
    public void ASequence_EndsWhereTheNextPropertyStarts_WithoutASemicolon()
    {
        var sheet = StyleParser.Parse("""
                                      class a {
                                          transition = 200ms ease-out
                                          padding = 4px
                                          state[hovered] = { opacity = 1; }
                                      }
                                      """);
        var a = sheet.Classes["a"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((ArrayValue)a["transition"]).Values, Has.Count.EqualTo(2));
            Assert.That(a["padding"], Is.EqualTo(new NumberValue(4, "px")));
            Assert.That(a.ContainsKey("state[hovered]"), Is.True);
        }
    }

    [Test]
    public void AVariable_CanHoldASequence()
    {
        var sheet = StyleParser.Parse("""
                                      var lift = 320ms cubic-bezier(0.2, 0.7, 0.3, 1);
                                      class a { transition = { translate-y = $lift; } }
                                      """);
        var block = (BlockValue)sheet.Classes["a"]["transition"];
        Assert.That(((ArrayValue)block.Properties["translate-y"]).Values, Has.Count.EqualTo(2));
    }

    [Test]
    public void AStrayCharacterInAValue_IsReportedNotLoopedOn()
    {
        Assert.Throws<StyleParseException>(() => StyleParser.Parse("class a { padding = 4px ) ; }"));
    }
}
