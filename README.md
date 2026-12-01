# Interactive Screen LOD

Keeps Consoles, Computers, Laptops, and Tablets readable from across the room while improving frame rates in screen-heavy bases.

In vanilla Stationeers, screens go blank past 10 m and too many active canvases in one room hurt FPS. This mod replaces `Computer.CheckPlayerWithinViewableRange` with distance-banded live rendering and cached RenderTexture snapshot proxies across all vanilla and modded screens.

## Requirements
- [StationeersLaunchPad](https://github.com/StationeersLaunchPad/StationeersLaunchPad) and BepInEx.
- Client-side only (no server installation required).

## Build & Deploy
```bash
dotnet build InteractiveScreenLod.csproj -c Release
./deploy.sh
```

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). AI tools are used for C# coding assistance only; design, review, and in-game testing are human-led. No AI-generated art, models, or audio.

## Licence

[MIT License](LICENSE).
