namespace FastPdf.Ocr;

/// <summary>A picture of 32-bit BGRA pixels without see-through parts.</summary>
public sealed record ColorPicture(byte[] Pixels, int Width, int Height)
{
    /// <summary>The mean color of a small square around a point, for each of blue, green and red from -1 to 1.</summary>
    internal (float B, float G, float R) Sample(double x, double y, double stepX, double stepY, int perSide)
    {
        double b = 0, g = 0, r = 0;
        for (var j = 0; j < perSide; j++)
            for (var i = 0; i < perSide; i++)
            {
                var across = (i + 0.5) / perSide - 0.5;
                var down = (j + 0.5) / perSide - 0.5;
                Add(x + across * stepX - down * stepY, y + across * stepY + down * stepX, ref b, ref g, ref r);
            }
        var scale = 2.0 / 255 / (perSide * perSide);
        return ((float)(b * scale - 1), (float)(g * scale - 1), (float)(r * scale - 1));
    }

    private void Add(double x, double y, ref double b, ref double g, ref double r)
    {
        x = Math.Clamp(x - 0.5, 0, Width - 1);
        y = Math.Clamp(y - 0.5, 0, Height - 1);
        var left = (int)x;
        var top = (int)y;
        var (fx, fy) = (x - left, y - top);
        var right = Math.Min(left + 1, Width - 1);
        var bottom = Math.Min(top + 1, Height - 1);
        Take((top * Width + left) * 4, (1 - fx) * (1 - fy), ref b, ref g, ref r);
        Take((top * Width + right) * 4, fx * (1 - fy), ref b, ref g, ref r);
        Take((bottom * Width + left) * 4, (1 - fx) * fy, ref b, ref g, ref r);
        Take((bottom * Width + right) * 4, fx * fy, ref b, ref g, ref r);
    }

    private void Take(int at, double weight, ref double b, ref double g, ref double r)
    {
        b += Pixels[at] * weight;
        g += Pixels[at + 1] * weight;
        r += Pixels[at + 2] * weight;
    }
}

/// <summary>
/// A tilted box. X and Y are its middle. Angle is the direction of the line in it, clockwise on the screen, in radians.
/// </summary>
internal readonly record struct Box(double X, double Y, double Width, double Height, double Angle)
{
    public bool IsTall => Height > Width * 1.5;

    /// <summary>The same place, read in another direction.</summary>
    public Box Turn(int quarters) => new(X, Y, quarters % 2 == 0 ? Width : Height, quarters % 2 == 0 ? Height : Width, Angle + quarters * Math.PI / 2);

    /// <summary>From the middle of the box along the line and across it.</summary>
    public (double X, double Y) At(double along, double across)
    {
        var (sin, cos) = Math.SinCos(Angle);
        return (X + along * cos - across * sin, Y + along * sin + across * cos);
    }
}
