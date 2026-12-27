namespace Glide.Tests;

public class ParserTests
{
    private static GlideAction Act(string line) => Assert.IsType<ParseResult.Command>(ActionParser.Parse(line)).Action;
    private static string Bad(string line) => Assert.IsType<ParseResult.Invalid>(ActionParser.Parse(line)).Reason;
    private static Target El(int id) => new Target.Element(id);
    private static Target At(double x, double y) => new Target.Point(new Pt(x, y));

    [Theory]
    [InlineData("click #3")] [InlineData("tap #3")] [InlineData("Click: #3")] [InlineData("- click #3")] [InlineData("1. click #3")]
    [InlineData("`click #3`")] [InlineData("click [3]")] [InlineData("click #3 \"Send\"")] [InlineData("CLICK #3.")]
    public void ClickForms(string line) => Assert.Equal(new Click(El(3)), Act(line));

    [Theory]
    [InlineData("click 640,400")] [InlineData("click @640,400")] [InlineData("click (640, 400)")] [InlineData("click 640, 400")]
    public void PointForms(string line) => Assert.Equal(new Click(At(640, 400)), Act(line));

    [Fact]
    public void ClickVariants()
    {
        Assert.Equal(new Click(El(3), Count: 2), Act("click #3 double"));
        Assert.Equal(new Click(El(3), MouseButton.Right), Act("right-click #3"));
        Assert.Equal(new Click(El(3), Mods: Mods.Ctrl | Mods.Shift), Act("click #3 with ctrl+shift"));
        Assert.Equal(new Click(El(3), Mods: Mods.Ctrl), Act("click #3 cmd"));
        Assert.Contains("target", Bad("click nowhere"));
        Assert.Contains("target", Bad("click #-1"));
    }

    [Theory]
    [InlineData("scroll down", 0, 5)] [InlineData("scroll up 3", 0, -3)] [InlineData("scroll left 2", -2, 0)] [InlineData("scroll 7", 0, 7)]
    [InlineData("scroll down 9999", 0, 100)] [InlineData("scroll down -2147483648", 0, 100)]
    public void Scrolls(string line, int dx, int dy) => Assert.Equal(new Scroll(null, dx, dy), Act(line));

    [Fact]
    public void ScrollTargetFirstOrLast()
    {
        Assert.Equal(new Scroll(El(5), 0, -3), Act("scroll #5 up 3"));
        Assert.Equal(new Scroll(El(5), 0, 3), Act("scroll down 3 at #5"));
    }

    [Fact]
    public void TypeAndSet()
    {
        Assert.Equal(new TypeText("hi\n"), Act("type \"hi\\n\""));
        Assert.Equal(new TypeText("say \"x\""), Act("type \"say \\\"x\\\"\""));
        Assert.Equal(new TypeText(@"C:\Users\me"), Act("type \"C:\\Users\\me\""));
        Assert.Equal(new SetText(El(7), "cats"), Act("set #7 to \"cats\""));
        Assert.Equal(new SetText(El(7), ""), Act("set #7 \"\""));
        Assert.Equal(ActionParser.UnterminatedQuote, Bad("type \"hello"));
        Assert.IsType<ParseResult.Prose>(ActionParser.Parse("Type the name of the file"));
    }

    [Fact]
    public void KeyForms()
    {
        Assert.Equal(new Keys([new(Mods.Ctrl | Mods.Shift, "t"), new(Mods.None, "enter")]), Act("key ctrl+shift+t enter"));
        Assert.Equal(new Keys([new(Mods.Ctrl, "l")]), Act("key cmd+l"));
        Assert.Equal(new Keys([new(Mods.None, "tab", 3)]), Act("key tab*3"));
        Assert.Equal(new Keys([new(Mods.Ctrl, ","), new(Mods.None, "escape")]), Act("key ctrl+,, esc"));
        Assert.Equal(new Keys([new(Mods.Ctrl | Mods.Shift, "=")]), Act("key ctrl++"));
        Assert.Equal(new Keys([new(Mods.Win, "d")]), Act("key win+d"));
        Assert.Contains("unknown key", Bad("key ctrl+banana"));
    }

    [Fact]
    public void ControlAndDrawing()
    {
        Assert.Equal(new Look(true), Act("look screenshot"));
        Assert.Equal(new Look(false), Act("look"));
        Assert.Equal(new Wait(1500), Act("wait 1.5s"));
        Assert.Equal(new Wait(15000), Act("wait 1e300"));
        Assert.Equal(new Done(), Act("Done!"));
        Assert.Equal(new Draw(new Drawing(DrawKind.Circle, El(4), Label: "here", Color: "red")), Act("circle #4 \"here\" red"));
        Assert.Equal(new Draw(new Drawing(DrawKind.Box, Rect: new Box(1, 2, 3, 4))), Act("box 1,2,3,4"));
        Assert.Equal(new Draw(new Drawing(DrawKind.Note, El(2), Label: "Click")), Act("note \"Click\" #2"));
        Assert.IsType<ParseResult.Prose>(ActionParser.Parse("Sure! Opening it now."));
        Assert.Null(ActionParser.Parse("```"));
        Assert.Contains("unknown command", Bad("frobnicate"));
    }

    [Fact]
    public void StreamsLineByLine()
    {
        var p = new StreamingParser();
        Assert.Empty(p.Feed("click #1"));
        Assert.Equal(new Click(El(12)), ((ParseResult.Command)Assert.Single(p.Feed("2\r\ndo"))).Action);
        Assert.Equal(new Done(), ((ParseResult.Command)Assert.Single(p.Feed("ne\n"))).Action);
        Assert.Empty(p.Finish());
    }
}
