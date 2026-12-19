import { useRef, useState, type FormEvent } from 'react';
import { ask, contentUrl } from '../api';
import { isInProgress, type Citation, type DocumentInfo, type HistoryTurn } from '../types';
import { splitCitations } from '../upload';

interface Props {
  documents: DocumentInfo[];
  selected: ReadonlySet<string>;
  onToggle(id: string): void;
  onSelect(ids: string[]): void;
}

interface Exchange {
  id: number;
  question: string;
  answer: string;
  citations: Citation[];
  cited: number[];
  state: 'streaming' | 'done' | 'refused' | 'error' | 'stopped';
  warning?: string;
  error?: string;
}

export function ChatWorkspace({ documents, selected, onToggle, onSelect }: Props) {
  const [question, setQuestion] = useState('');
  const [exchanges, setExchanges] = useState<Exchange[]>([]);
  const [drawer, setDrawer] = useState<Citation | null>(null);
  const controller = useRef<AbortController | null>(null);
  const nextId = useRef(0);

  const ready = documents.filter((d) => d.status === 'Ready');
  const scope = documents.filter((d) => selected.has(d.id));
  const allTags = [...new Set(ready.flatMap((d) => d.tags))].sort();
  const streaming = exchanges.at(-1)?.state === 'streaming';
  const blocked = ready.length === 0;

  async function submit(e: FormEvent) {
    e.preventDefault();
    const text = question.trim();
    if (!text || streaming || blocked) return;

    const id = nextId.current++;
    const update = (change: (x: Exchange) => Partial<Exchange>) =>
      setExchanges((all) => all.map((x) => (x.id === id ? { ...x, ...change(x) } : x)));
    const history: HistoryTurn[] = exchanges.filter((x) => x.state === 'done').slice(-3)
      .flatMap((x) => [{ role: 'user', content: x.question }, { role: 'assistant', content: x.answer }]);

    setQuestion('');
    setExchanges((all) => [...all, { id, question: text, answer: '', citations: [], cited: [], state: 'streaming' }]);
    const abort = new AbortController();
    controller.current = abort;
    try {
      await ask(text, [...selected], history, {
        onWarning: (w) => update(() => ({ warning: `${w.message} (${w.skipped.map((s) => `${s.fileName}: ${s.status}`).join(', ')})` })),
        onCitations: (citations) => update(() => ({ citations })),
        onDelta: (delta) => update((x) => ({ answer: x.answer + delta })),
        // The final answer replaces the streamed text: the server has checked its citations.
        onDone: (done) => update(() => ({ answer: done.answer, cited: done.cited, state: done.refused ? 'refused' : 'done' })),
      }, abort.signal);
    } catch (err) {
      update(() => (abort.signal.aborted ? { state: 'stopped' } : { state: 'error', error: (err as Error).message }));
    }
  }

  return (
    <section className="panel chat" aria-label="Ask questions">
      <h2>2. Ask questions</h2>
      <div className="scope">
        <span className="muted">Searching:</span>
        {scope.length === 0
          ? <span className="chip">All {ready.length} ready document{ready.length === 1 ? '' : 's'}</span>
          : scope.map((d) => (
            <button key={d.id} className={`chip${d.status === 'Ready' ? '' : ' warn'}`} onClick={() => onToggle(d.id)} title="Remove from scope">
              {d.fileName}{d.status !== 'Ready' && ` (${d.status})`} ×
            </button>
          ))}
        {scope.length > 0 && <button className="link" onClick={() => onSelect([])}>Search all</button>}
        {allTags.length > 0 && <span className="muted">Tag:</span>}
        {allTags.map((tag) => (
          <button key={tag} className="chip tag" onClick={() => onSelect(ready.filter((d) => d.tags.includes(tag)).map((d) => d.id))}>#{tag}</button>
        ))}
      </div>
      {scope.some(isInProgress) && <div className="banner warn">Some selected documents are still being processed and won't be searched yet.</div>}

      <div className="messages" aria-live="polite">
        {exchanges.length === 0 && (
          <p className="muted empty">{blocked
            ? 'Upload a document and wait until its status is Ready. Then ask your question here.'
            : 'Ask something about your documents. Every answer shows where it came from.'}</p>
        )}
        {exchanges.map((x) => (
          <article key={x.id}>
            <p className="question">{x.question}</p>
            {x.warning && <div className="banner warn small">{x.warning}</div>}
            <div className={`answer ${x.state}`}>
              {x.answer ? <Answer exchange={x} onOpen={setDrawer} /> : x.state === 'streaming' && <span className="muted">Searching your documents…</span>}
              {x.state === 'streaming' && x.answer && <span className="cursor" />}
              {x.state === 'stopped' && <p className="muted small">Stopped. This answer is incomplete and wasn't checked.</p>}
              {x.error && <p className="error-text">{x.error}</p>}
            </div>
            {x.state === 'done' && (
              <div className="sources">
                {x.citations.filter((c) => x.cited.includes(c.number)).map((c) => (
                  <button key={c.chunkId} className="chip" onClick={() => setDrawer(c)}>
                    [{c.number}] {c.fileName}{c.page ? `, page ${c.page}` : ''}{c.section ? `, ${c.section}` : ''}
                  </button>
                ))}
              </div>
            )}
          </article>
        ))}
      </div>

      <form onSubmit={(e) => void submit(e)}>
        <input value={question} onChange={(e) => setQuestion(e.target.value)} maxLength={2000} disabled={blocked}
          placeholder={blocked ? 'Upload a document first' : 'Type your question'} aria-label="Question" />
        {streaming
          ? <button type="button" onClick={() => controller.current?.abort()}>Stop</button>
          : <button type="submit" className="primary" disabled={blocked || !question.trim()}>Ask</button>}
      </form>

      {drawer && (
        <aside className="drawer" role="dialog" aria-label={`Source ${drawer.number}`}>
          <div className="drawer-head"><h3>Source [{drawer.number}]</h3><button onClick={() => setDrawer(null)}>Close</button></div>
          <dl className="small">
            <dt>Document</dt><dd>{drawer.fileName}</dd>
            {drawer.page && <><dt>Page</dt><dd>{drawer.page}</dd></>}
            {drawer.section && <><dt>Section</dt><dd>{drawer.section}</dd></>}
            <dt>Chunk ID</dt><dd className="mono">{drawer.chunkId}</dd>
            <dt>Blob</dt><dd className="mono">{drawer.blobName}</dd>
            <dt>Relevance</dt><dd>{drawer.score}</dd>
          </dl>
          <blockquote>{drawer.excerpt}</blockquote>
          <a href={contentUrl(drawer.documentId)} download>Download the document</a>
        </aside>
      )}
    </section>
  );
}

function Answer({ exchange, onOpen }: { exchange: Exchange; onOpen(c: Citation): void }) {
  return (
    <p>
      {splitCitations(exchange.answer).map((part, i) => {
        if (typeof part === 'string') return <span key={i}>{part}</span>;
        const citation = exchange.citations.find((c) => c.number === part);
        return citation && <button key={i} className="cite" onClick={() => onOpen(citation)} aria-label={`Open source ${part}`}>{part}</button>;
      })}
    </p>
  );
}
