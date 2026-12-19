import { useRef, useState, type DragEvent } from 'react';
import { contentUrl, deleteDocument, reindexDocument, uploadDocument } from '../api';
import { isInProgress, type AppConfig, type DocumentInfo, type DocumentStatus } from '../types';
import { checkFile, formatSize } from '../upload';

interface Props {
  config: AppConfig;
  documents: DocumentInfo[];
  selected: ReadonlySet<string>;
  onToggle(id: string): void;
  onChanged(): Promise<void>;
}

interface UploadItem {
  key: number;
  name: string;
  percent: number;
  error?: string;
}

const STEPS: DocumentStatus[] = ['Uploaded', 'Processing', 'Chunking', 'Indexed', 'Ready'];

export function Library({ config, documents, selected, onToggle, onChanged }: Props) {
  const [uploads, setUploads] = useState<UploadItem[]>([]);
  const [tags, setTags] = useState('');
  const [dragging, setDragging] = useState(false);
  const [openId, setOpenId] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const nextKey = useRef(0);

  async function upload(files: FileList | null) {
    for (const file of Array.from(files ?? [])) {
      const key = nextKey.current++;
      const update = (change: Partial<UploadItem>) => setUploads((all) => all.map((u) => (u.key === key ? { ...u, ...change } : u)));
      const problem = checkFile(file, config);
      setUploads((all) => [...all, { key, name: file.name, percent: 0, error: problem ?? undefined }]);
      if (problem) continue;
      try {
        await uploadDocument(file, tags, (percent) => update({ percent }));
        setUploads((all) => all.filter((u) => u.key !== key));
        await onChanged();
      } catch (e) {
        update({ error: (e as Error).message });
      }
    }
    if (input.current) input.current.value = '';
  }

  async function run(action: () => Promise<unknown>) {
    setActionError(null);
    try {
      await action();
    } catch (e) {
      setActionError((e as Error).message);
    }
    await onChanged();
  }

  function drop(e: DragEvent) {
    e.preventDefault();
    setDragging(false);
    void upload(e.dataTransfer.files);
  }

  return (
    <section className="panel library" aria-label="Document library">
      <h2>1. Upload documents</h2>
      <div
        className={`dropzone${dragging ? ' dragging' : ''}`}
        onDragOver={(e) => { e.preventDefault(); setDragging(true); }}
        onDragLeave={() => setDragging(false)}
        onDrop={drop}
      >
        <p>Drag files here, or <button className="link" onClick={() => input.current?.click()}>choose files</button></p>
        <p className="muted small">{config.allowedExtensions.join(', ')} up to {formatSize(config.maxUploadBytes)}</p>
        <input ref={input} type="file" multiple hidden accept={config.allowedExtensions.join(',')} onChange={(e) => void upload(e.target.files)} />
      </div>
      <label className="tags">Tags for new uploads
        <input value={tags} onChange={(e) => setTags(e.target.value)} placeholder="hr, policies" />
      </label>

      {uploads.map((u) => (
        <div key={u.key} className="upload">
          <span className="name">{u.name}</span>
          {u.error
            ? <><span className="error-text">{u.error}</span><button className="link" onClick={() => setUploads((all) => all.filter((x) => x.key !== u.key))}>Dismiss</button></>
            : <progress max={100} value={u.percent} aria-label={`Uploading ${u.name}`} />}
        </div>
      ))}

      <h2>Library</h2>
      {actionError && <div className="banner error" role="alert">{actionError}</div>}
      {documents.length === 0 && <p className="muted">No documents yet. Upload one to start asking questions.</p>}
      <ul className="documents">
        {documents.map((d) => (
          <li key={d.id}>
            <div className="doc-row">
              <input
                type="checkbox" checked={selected.has(d.id)} disabled={d.status !== 'Ready' && !selected.has(d.id)}
                onChange={() => onToggle(d.id)} aria-label={`Ask about ${d.fileName}`}
              />
              <button className="name link" onClick={() => setOpenId(openId === d.id ? null : d.id)} aria-expanded={openId === d.id}>{d.fileName}</button>
              <span className={`status ${d.status.toLowerCase()}`}>{d.status}{isInProgress(d) && '…'}</span>
            </div>
            {isInProgress(d) && <progress max={STEPS.length - 1} value={STEPS.indexOf(d.status)} aria-label={`Processing ${d.fileName}`} />}
            {d.error && <p className="error-text small">{d.error}</p>}
            {openId === d.id && (
              <div className="details small">
                <dl>
                  <dt>Size</dt><dd>{formatSize(d.sizeBytes)}</dd>
                  <dt>Uploaded</dt><dd>{new Date(d.uploadedAt).toLocaleString()}</dd>
                  <dt>Pages</dt><dd>{d.pageCount ?? 'n/a'}</dd>
                  <dt>Chunks</dt><dd>{d.chunkCount ?? '–'}</dd>
                  <dt>Read with</dt><dd>{d.extractor ?? '–'}</dd>
                  <dt>Index version</dt><dd>{d.version}</dd>
                  <dt>Tags</dt><dd>{d.tags.join(', ') || 'none'}</dd>
                  <dt>Blob</dt><dd className="mono">{d.blobName}</dd>
                </dl>
                <div className="actions">
                  <a href={contentUrl(d.id)} download>Download</a>
                  <button disabled={isInProgress(d)} onClick={() => void run(() => reindexDocument(d.id))}>Re-index</button>
                  <button className="danger" onClick={() => {
                    if (window.confirm(`Delete ${d.fileName}? This removes the file and its index.`)) void run(() => deleteDocument(d.id));
                  }}>Delete</button>
                </div>
              </div>
            )}
          </li>
        ))}
      </ul>
    </section>
  );
}
