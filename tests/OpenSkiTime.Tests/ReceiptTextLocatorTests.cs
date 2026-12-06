using OpenSkiTime.Recognition;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ReceiptTextLocatorTests
{
    // Draws rows of character-sized dark bars (3 px wide, 9 px tall, 7 px pitch) on paper, beside large dark shapes.
    private static GrayRaster Photograph(int rows, int left, int top, int pitch = 13)
    {
        const int width = 600, height = 900;
        var pixels = new byte[width * height];
        for (var y = 0; y < height; y++) { for (var x = 0; x < width; x++) { pixels[y * width + x] = (byte)(170 + (x * 7 + y * 3) % 40); } }
        // Background pattern: large blobs, not character-sized.
        for (var y = 50; y < 250; y++) { for (var x = 400; x < 560; x++) { pixels[y * width + x] = 60; } }
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < 16; c++)
            {
                if (c is 3 or 7) { continue; } // spaces between sequence, channel and time
                var x0 = left + c * 7 + r / 10; var y0 = top + r * pitch;
                for (var y = y0; y < y0 + 9; y++) { for (var x = x0; x < x0 + 3 + (c % 3 == 0 ? 2 : 0); x++) { pixels[y * width + x] = 40; } }
            }
        }
        return new(width, height, pixels);
    }

    [Fact]
    public void LocatesTheBlockOfPrintedRowsAndItsCharacterHeight()
    {
        var block = ReceiptTextLocator.Locate(Photograph(40, 120, 300));
        Assert.NotNull(block);
        Assert.InRange(block.CharacterHeight, 8, 10);
        Assert.InRange(block.Lines, 38, 40);
        // The block covers every printed row with a margin and does not reach the background blob.
        Assert.True(block.X <= 120 && block.X + block.Width >= 120 + 16 * 7 + 4);
        Assert.True(block.Y <= 300 && block.Y + block.Height >= 300 + 39 * 13 + 9);
        Assert.True(block.X + block.Width < 400);
    }

    [Fact]
    public void FindsNothingWithoutEnoughPrintedRows()
    {
        Assert.Null(ReceiptTextLocator.Locate(Photograph(3, 120, 300)));
        Assert.Null(ReceiptTextLocator.Locate(new GrayRaster(100, 100, Enumerable.Repeat((byte)200, 100 * 100).ToArray())));
    }
}
