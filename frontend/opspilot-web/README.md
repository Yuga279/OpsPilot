# OpsPilot frontend

This React/Vite application is an independently runnable deployable. It uses
only public frontend configuration; never put API keys or secrets in `VITE_*`
variables because Vite embeds them in browser assets.

```powershell
Copy-Item .env.example .env
npm ci
.\run.ps1
```

Set `VITE_API_BASE_URL` in this application's `.env` to an absolute HTTP(S)
.NET API origin. The typed frontend configuration validates it at startup.
The frontend currently provides the foundation shell; API-backed screens are
not implemented yet.
