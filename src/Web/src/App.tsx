import { useCallback, useEffect, useState } from 'react';
import { getConfig, listDocuments } from './api';
import { ChatWorkspace } from './components/ChatWorkspace';
import { Library } from './components/Library';
import { isInProgress, type AppConfig, type DocumentInfo } from './types';

const POLL_MS = 2000;

export function App() {
  const [config, setConfig] = useState<AppConfig | null>(null);
  const [documents, setDocuments] = useState<DocumentInfo[]>([]);
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [error, setError] = useState<string | null>(null);

  const refresh = useCallback(async () => {
    try {
      const docs = await listDocuments();
      setDocuments(docs);
      // Drop deleted documents from the question scope.
      setSelected((current) => new Set([...current].filter((id) => docs.some((d) => d.id === id))));
      setError(null);
    } catch (e) {
      setError((e as Error).message);
    }
  }, []);

  useEffect(() => {
    let active = true;
    Promise.all([getConfig(), listDocuments()]).then(
      ([c, docs]) => { if (active) { setConfig(c); setDocuments(docs); } },
      (e: Error) => { if (active) setError(e.message); },
    );
    return () => { active = false; };
  }, []);

  // Poll only while something is being processed.
  const busy = documents.some(isInProgress);
  useEffect(() => {
    if (!busy) return;
    const timer = setInterval(() => void refresh(), POLL_MS);
    return () => clearInterval(timer);
  }, [busy, refresh]);

  const toggle = (id: string) => setSelected((current) => {
    const next = new Set(current);
    if (!next.delete(id)) next.add(id);
    return next;
  });

  return (
    <div className="app">
      <header>
        <h1>Document Q&amp;A</h1>
        {config?.demoMode && <span className="badge">Demo mode: sample AI, no Azure</span>}
        <span className="spacer" />
        {config?.user && <span className="muted">{config.user}</span>}
      </header>
      {error && <div className="banner error" role="alert">{error} <button className="link" onClick={() => void refresh()}>Try again</button></div>}
      <main>
        {config
          ? <Library config={config} documents={documents} selected={selected} onToggle={toggle} onChanged={refresh} />
          : <section className="panel muted">Loading…</section>}
        <ChatWorkspace documents={documents} selected={selected} onToggle={toggle} onSelect={(ids) => setSelected(new Set(ids))} />
      </main>
    </div>
  );
}
