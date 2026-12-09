using System.Drawing;
using Xunit;

namespace FolderGitStatus.Tests
{
    public class ColorTextTests
    {
        [Fact]
        public void Formats_opaque_colors_as_rgb_hex()
        {
            Assert.Equal("#E5534B", ColorText.Format(Color.FromArgb(0xE5, 0x53, 0x4B)));
        }

        [Fact]
        public void Formats_translucent_colors_with_alpha()
        {
            Assert.Equal("#80E5534B", ColorText.Format(Color.FromArgb(0x80, 0xE5, 0x53, 0x4B)));
        }

        [Theory]
        [InlineData("#E5534B", 255, 0xE5, 0x53, 0x4B)]
        [InlineData("e5534b", 255, 0xE5, 0x53, 0x4B)]
        [InlineData(" #3fb950 ", 255, 0x3F, 0xB9, 0x50)]
        [InlineData("#80E5534B", 0x80, 0xE5, 0x53, 0x4B)]
        [InlineData("229, 83, 75", 255, 229, 83, 75)]           // saved by the legacy options page
        [InlineData("128, 229, 83, 75", 128, 229, 83, 75)]
        [InlineData("Red", 255, 255, 0, 0)]
        public void Parses(string text, int a, int r, int g, int b)
        {
            var color = ColorText.Parse(text);

            Assert.NotNull(color);
            Assert.Equal(Color.FromArgb(a, r, g, b).ToArgb(), color.Value.ToArgb());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("#E553")]
        [InlineData("#GGGGGG")]
        [InlineData("300, 0, 0")]
        [InlineData("1, 2")]
        [InlineData("not a color")]
        public void Rejects(string text)
        {
            Assert.Null(ColorText.Parse(text));
        }

        [Fact]
        public void Round_trips()
        {
            var color = Color.FromArgb(0xD2, 0x99, 0x22);

            Assert.Equal(color.ToArgb(), ColorText.Parse(ColorText.Format(color)).Value.ToArgb());
        }
    }
}
