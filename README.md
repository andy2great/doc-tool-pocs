# DOCX Editor POC

A proof-of-concept comparing three embedded document editing solutions for `.docx` files within a single Angular application.

## Editors compared

| Tab | Technology | Approach |
|-----|-----------|----------|
| **OnlyOffice** | OnlyOffice Document Server | Full collaborative editor embedded via `DocsAPI.DocEditor` iframe |
| **Aspose** | Aspose.Words (.NET) | DOCX → HTML preview; `contenteditable` editing saved back via HTML → DOCX conversion |
| **Syncfusion** | Syncfusion EJ2 Document Editor | Native Angular component loading SFDT (Syncfusion's document format) |

## Architecture

```
┌─────────────────────────────────────────────────────┐
│  Browser (Angular + Syncfusion EJ2)  :4200           │
└──────────┬──────────────────────────────────────────┘
           │ HTTP
┌──────────▼──────────┐     ┌─────────────────────────┐
│  Backend (.NET 8)   │────▶│  SQL Server 2022        │
│  ASP.NET Minimal API│     │  OnlyOfficeDB.Documents  │
│  :5000              │     └─────────────────────────┘
└──────────┬──────────┘
           │ HTTP (internal Docker network)
┌──────────▼──────────┐
│  OnlyOffice Document│
│  Server             │
│  :80                │
└─────────────────────┘
```

All four services run via Docker Compose on a shared `app_network` bridge network.

## Prerequisites

- [Docker Desktop](https://www.docker.com/products/docker-desktop/)
- Syncfusion license key (community license available free at syncfusion.com)
- Aspose.Words license (or runs in evaluation mode with watermarks)

## Running

```bash
docker compose up --build
```

Wait ~60 seconds for OnlyOffice to initialise, then open:

- **App** — http://localhost:4200
- **OnlyOffice** — http://localhost (direct access)
- **Backend API** — http://localhost:5000

To stop and remove containers:

```bash
docker compose down
```

To also wipe all stored documents and OnlyOffice data:

```bash
docker compose down -v
```

## Backend API

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/api/files` | List all uploaded documents |
| `POST` | `/api/files/upload` | Upload a `.docx` file |
| `GET` | `/api/files/{id}/download` | Download raw `.docx` |
| `DELETE` | `/api/files/{id}` | Delete a document |
| `GET` | `/api/editor-config/{id}` | Get OnlyOffice editor config JSON |
| `POST` | `/api/files/{id}/forcesave` | Trigger OnlyOffice forcesave and wait for callback |
| `POST` | `/api/callback` | OnlyOffice save callback (called by OnlyOffice server) |
| `GET` | `/api/aspose/preview/{id}` | Render DOCX as self-contained HTML (Aspose) |
| `POST` | `/api/aspose/save/{id}` | Save edited HTML back to DOCX (Aspose) |
| `GET` | `/api/syncfusion/sfdt/{id}` | Convert DOCX to SFDT for Syncfusion editor |
| `POST` | `/api/syncfusion/save/{id}` | Save Syncfusion-exported `.docx` back to DB |

## Key implementation notes

- **OnlyOffice save flow**: The frontend calls `/api/files/{id}/forcesave`, which sends a `forcesave` command to the OnlyOffice Command Service. OnlyOffice then POSTs the saved file URL to `/api/callback`, which downloads and persists the file. The backend uses a `TaskCompletionSource` to wait up to 10 seconds for the callback before returning.
- **OnlyOffice private IP**: The `start.sh` entrypoint patches the OnlyOffice `local.json` to allow `allowPrivateIPAddress`, so the server can call back to the backend's Docker service name.
- **Document key**: The editor config key is a SHA-256 hash of `{id}:{fileName}:{updatedAt}`, ensuring OnlyOffice invalidates its cache whenever the file is updated.
- **JWT disabled**: OnlyOffice JWT validation is off (`JWT_ENABLED=false`) for POC simplicity.

## Tech stack

| Layer | Technology |
|-------|-----------|
| Frontend | Angular 18, Syncfusion EJ2 Angular |
| Backend | ASP.NET Core 8 minimal API |
| Database | SQL Server 2022 |
| Document editors | OnlyOffice Document Server, Aspose.Words 25.1, Syncfusion EJ2 WordEditor |
| Infrastructure | Docker Compose |
