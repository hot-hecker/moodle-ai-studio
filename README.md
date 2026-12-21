# Moodle AI Studio

An upgraded frontend & backend proxy for legacy Moodle (`grietmoodle.com/moodle`) with:
- Legacy Moodle authentication (Username/Password + `MoodleSession` cookie fallback)
- Grouped course & VPL task browser (`TASK 1`–`TASK 15` and extra units)
- Gemini API key integration (**With Explanation** / **Code Only** modes)
- **Hail Mary** auto-fix loop (compiles/runs C code, sends errors to Gemini, repeats up to your configurable retry cap until 0 errors)
- Zero-setup C runner (uses local `gcc`/`clang` if available, or falls back to free public Judge0 CE / Wandbox C runner APIs) + optional Moodle VPL runner mode

## Run Locally
```powershell
cd C:\Users\dell\.gemini\antigravity\scratch\moodle-ai-studio
dotnet run
```
Then open `http://localhost:5080`.

## Free Hosting (Docker)
Deploy using the included `Dockerfile` on Render, Railway, or Fly.io (includes `gcc` in the container so all Moodle users can compile C programs without installing anything).
