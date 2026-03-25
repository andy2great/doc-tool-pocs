import { Component, ElementRef, OnInit, ViewChild } from '@angular/core';
import { CommonModule } from '@angular/common';
import { HttpClient, HttpEventType } from '@angular/common/http';
import { DomSanitizer, SafeResourceUrl } from '@angular/platform-browser';
import {
  DocumentEditorContainerComponent,
  DocumentEditorContainerModule,
  ToolbarService
} from '@syncfusion/ej2-angular-documenteditor';

declare const DocsAPI: any;

interface DocFile {
  id: number;
  fileName: string;
  uploadedAt: string;
  updatedAt: string;
}

type ActiveTab = 'onlyoffice' | 'aspose' | 'syncfusion';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [CommonModule, DocumentEditorContainerModule],
  providers: [ToolbarService],
  templateUrl: './app.component.html',
  styleUrl: './app.component.scss'
})
export class AppComponent implements OnInit {
  files: DocFile[] = [];
  selectedFile: DocFile | null = null;
  activeTab: ActiveTab = 'onlyoffice';
  loading = false;
  saving = false;
  uploading = false;
  uploadProgress = 0;

  // OnlyOffice
  private editor: any = null;
  private apiScriptLoaded = false;

  // Aspose
  asposePreviewUrl: SafeResourceUrl | null = null;
  asposeEditing = false;

  @ViewChild('fileInput') fileInput!: ElementRef<HTMLInputElement>;
  @ViewChild('syncContainer') syncContainer!: DocumentEditorContainerComponent;

  private syncReady = false;
  private pendingSfdt: string | null = null;

  private readonly API_URL = 'http://localhost:5000';
  private readonly ONLYOFFICE_URL = 'http://localhost';

  constructor(private http: HttpClient, private sanitizer: DomSanitizer) {}

  ngOnInit(): void {
    this.loadFiles();
  }

  loadFiles(): void {
    this.http.get<DocFile[]>(`${this.API_URL}/api/files`).subscribe({
      next: files => this.files = files,
      error: err => console.error('Failed to load files', err)
    });
  }

  switchTab(tab: ActiveTab): void {
    if (tab === this.activeTab) return;
    this.activeTab = tab;
    this.clearEditors();
    if (this.selectedFile) this.loadForActiveTab(this.selectedFile);
  }

  private clearEditors(): void {
    if (this.editor) {
      try { this.editor.destroyEditor(); } catch {}
      this.editor = null;
    }
    if (this.asposePreviewUrl) {
      this.asposePreviewUrl = null;
    }
  }

  triggerUpload(): void {
    this.fileInput.nativeElement.click();
  }

  onFileSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    if (!file) return;
    if (!file.name.endsWith('.docx')) {
      alert('Only .docx files are supported.');
      input.value = '';
      return;
    }
    this.uploadFile(file);
    input.value = '';
  }

  private uploadFile(file: File): void {
    this.uploading = true;
    this.uploadProgress = 0;
    const formData = new FormData();
    formData.append('file', file);

    this.http.post<DocFile>(`${this.API_URL}/api/files/upload`, formData, {
      reportProgress: true,
      observe: 'events'
    }).subscribe({
      next: event => {
        if (event.type === HttpEventType.UploadProgress && event.total)
          this.uploadProgress = Math.round(100 * event.loaded / event.total);
        else if (event.type === HttpEventType.Response) {
          this.uploading = false;
          this.loadFiles();
        }
      },
      error: err => { console.error('Upload failed', err); this.uploading = false; }
    });
  }

  deleteFile(file: DocFile, event: MouseEvent): void {
    event.stopPropagation();
    if (!confirm(`Delete "${file.fileName}"?`)) return;
    this.http.delete(`${this.API_URL}/api/files/${file.id}`).subscribe({
      next: () => {
        if (this.selectedFile?.id === file.id) this.closeEditor();
        this.loadFiles();
      },
      error: err => console.error('Delete failed', err)
    });
  }

  openFile(file: DocFile): void {
    if (this.loading) return;
    this.selectedFile = file;
    this.clearEditors();
    this.loadForActiveTab(file);
  }

  private loadForActiveTab(file: DocFile): void {
    if (this.activeTab === 'onlyoffice') this.loadOnlyOffice(file);
    else if (this.activeTab === 'aspose') this.loadAspose(file);
    else this.loadSyncfusion(file);
  }

  // ── OnlyOffice ──────────────────────────────────────────────────────────────

  private loadOnlyOffice(file: DocFile): void {
    this.loading = true;
    this.http.get<any>(`${this.API_URL}/api/editor-config/${file.id}`).subscribe({
      next: config => this.loadAndInit(config),
      error: err => { console.error('Failed to get config', err); this.loading = false; }
    });
  }

  private loadAndInit(config: any): void {
    const fullConfig = {
      ...config,
      events: { onRequestClose: () => this.closeEditor() }
    };
    if (this.apiScriptLoaded) { this.initEditor(fullConfig); return; }

    const script = document.createElement('script');
    script.src = `${this.ONLYOFFICE_URL}/web-apps/apps/api/documents/api.js`;
    script.onload = () => { this.apiScriptLoaded = true; this.initEditor(fullConfig); };
    script.onerror = () => { console.error('Failed to load OnlyOffice API'); this.loading = false; };
    document.head.appendChild(script);
  }

  private initEditor(config: any): void {
    const container = document.getElementById('editor-container');
    if (container) container.innerHTML = '';
    this.editor = new DocsAPI.DocEditor('editor-container', config);
    this.loading = false;
  }

  closeEditor(): void {
    if (this.editor) {
      try { this.editor.destroyEditor(); } catch {}
      this.editor = null;
    }
    this.selectedFile = null;
    this.loadFiles();
  }

  saveAndClose(): void {
    if (!this.selectedFile || !this.editor) { this.closeEditor(); return; }
    const id = this.selectedFile.id;
    this.saving = true;
    this.http.post(`${this.API_URL}/api/files/${id}/forcesave`, {}).subscribe({
      next: () => { this.saving = false; this.closeEditor(); },
      error: () => { this.saving = false; this.closeEditor(); }
    });
  }

  closeAspose(): void {
    this.asposePreviewUrl = null;
    this.selectedFile = null;
    this.asposeEditing = false;
  }

  downloadDocx(): void {
    if (!this.selectedFile) return;
    const a = document.createElement('a');
    a.href = `${this.API_URL}/api/files/${this.selectedFile.id}/download`;
    a.download = this.selectedFile.fileName;
    a.click();
  }

  enableAsposeEdit(): void {
    const iframe = document.querySelector('.aspose-frame') as HTMLIFrameElement;
    if (!iframe?.contentDocument) return;
    iframe.contentDocument.body.contentEditable = 'true';
    iframe.contentDocument.body.style.outline = 'none';
    this.asposeEditing = true;
  }

  saveAsposeChanges(): void {
    const iframe = document.querySelector('.aspose-frame') as HTMLIFrameElement;
    if (!iframe?.contentDocument || !this.selectedFile) return;
    const html = iframe.contentDocument.documentElement.outerHTML;
    this.saving = true;
    this.http.post(`${this.API_URL}/api/aspose/save/${this.selectedFile.id}`, html, {
      headers: { 'Content-Type': 'text/html; charset=utf-8' }
    }).subscribe({
      next: () => {
        this.saving = false;
        this.asposeEditing = false;
        // Reload the preview to reflect saved content
        if (this.selectedFile) this.loadAspose(this.selectedFile);
      },
      error: err => { console.error('Aspose save failed', err); this.saving = false; }
    });
  }

  // ── Syncfusion ───────────────────────────────────────────────────────────────

  onSyncCreated(): void {
    this.syncReady = true;
    if (this.pendingSfdt) {
      this.syncContainer.documentEditor.open(this.pendingSfdt);
      this.pendingSfdt = null;
    }
  }

  private loadSyncfusion(file: DocFile): void {
    this.loading = true;
    this.syncReady = false;
    this.pendingSfdt = null;
    this.http.get(`${this.API_URL}/api/syncfusion/sfdt/${file.id}`, { responseType: 'text' }).subscribe({
      next: sfdt => {
        this.loading = false;
        if (this.syncReady) {
          this.syncContainer.documentEditor.open(sfdt);
        } else {
          this.pendingSfdt = sfdt;
        }
      },
      error: err => { console.error('Syncfusion load failed', err); this.loading = false; }
    });
  }

  saveSyncfusion(): void {
    if (!this.selectedFile) return;
    this.saving = true;
    this.syncContainer.documentEditor.saveAsBlob('Docx').then((blob: Blob) => {
      const form = new FormData();
      form.append('file', blob, this.selectedFile!.fileName);
      this.http.post(`${this.API_URL}/api/syncfusion/save/${this.selectedFile!.id}`, form).subscribe({
        next: () => { this.saving = false; },
        error: err => { console.error('Syncfusion save failed', err); this.saving = false; }
      });
    });
  }

  // ── Aspose ──────────────────────────────────────────────────────────────────

  loadAspose(file: DocFile): void {
    this.loading = true;
    this.http.get(`${this.API_URL}/api/aspose/preview/${file.id}`, { responseType: 'text' }).subscribe({
      next: html => {
        const blob = new Blob([html], { type: 'text/html' });
        const url  = URL.createObjectURL(blob);
        this.asposePreviewUrl = this.sanitizer.bypassSecurityTrustResourceUrl(url);
        this.loading = false;
      },
      error: err => { console.error('Aspose preview failed', err); this.loading = false; }
    });
  }
}
