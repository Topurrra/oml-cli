# Ported: pixelmatch

`QaPixelMatch.cs` is a C# port of the colour-distance and anti-aliasing logic of pixelmatch
(https://github.com/mapbox/pixelmatch), ISC licence, Copyright (c) Mapbox. The licence text is in
`licenses/pixelmatch-LICENSE.txt` and is kept with the port, as the licence requires. Also listed in `THIRD-PARTY-NOTICES.md`.

What is ported: the YIQ colour distance (`colorDelta`), the anti-aliasing test (`antialiased`, `hasManySiblings`), the maximum
distance 35215 scaled by threshold squared, and the diff picture (faded grey, red for a difference, yellow for anti-aliasing).
What is oml's own: the PNG reading and writing (`QaPng.cs`, `src/Shared/ScreenshotSize.cs`), the mask painting, and everything
around the comparison (`QaExpect.Screenshot.cs`).
