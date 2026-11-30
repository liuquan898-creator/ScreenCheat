namespace ScreenCheat;

/// <summary>
/// One look for the desktop pet. Draws a frame in logical units inside a
/// <see cref="PetArt.Width"/> × <see cref="PetArt.Height"/> box; the caller has already
/// applied the DPI scale to the graphics.
/// </summary>
internal interface IPetLook : IDisposable
{
    void Draw(Graphics g, float t);
}

/// <summary>The original code-drawn hacker in a cat-ear hood.</summary>
internal sealed class HackerLook : IPetLook
{
    public void Draw(Graphics g, float t) => PetArt.Draw(g, t);

    public void Dispose()
    {
    }
}
