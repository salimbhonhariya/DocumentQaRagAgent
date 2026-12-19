import { readSse } from './sse';
import type { AppConfig, Citation, DocumentInfo, DoneEvent, HistoryTurn, ScopeWarning } from './types';

// The API requires this header on changes, which stops other websites sending requests as the user.
const HEADERS = { 'X-DocQa-Request': '1' };

export class ApiError extends Error {
  constructor(readonly status: number, message: string, readonly code?: string) {
    super(message);
  }
}

function toError(status: number, body: string): ApiError {
  if (status === 401) return new ApiError(401, 'Your session has ended. Reload the page to sign in again.');
  if (status === 413) return new ApiError(413, 'The file is too large.');
  if (status === 429) return new ApiError(429, 'Too many requests. Wait a minute and try again.');
  try {
    const problem = JSON.parse(body) as { detail?: string; title?: string; code?: string };
    return new ApiError(status, problem.detail ?? problem.title ?? `Request failed (${status}).`, problem.code);
  } catch {
    return new ApiError(status, `Request failed (${status}).`);
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(path, { ...init, headers: HEADERS }).catch(() => {
    // An expired sign-in also ends up here: the redirect to the login page is blocked for API calls.
    throw new ApiError(0, "Couldn't reach the server. If you've been away for a while, reload the page to sign in again.");
  });
  if (!response.ok) throw toError(response.status, await response.text());
  return response.status === 204 ? (undefined as T) : ((await response.json()) as T);
}

export const getConfig = () => request<AppConfig>('/api/config');
export const listDocuments = () => request<DocumentInfo[]>('/api/documents');
export const reindexDocument = (id: string) => request<DocumentInfo>(`/api/documents/${id}/reindex`, { method: 'POST' });
export const deleteDocument = (id: string) => request<void>(`/api/documents/${id}`, { method: 'DELETE' });
export const contentUrl = (id: string) => `/api/documents/${id}/content`;

/** Uses XMLHttpRequest because fetch can't report upload progress. */
export function uploadDocument(file: File, tags: string, onProgress: (percent: number) => void): Promise<DocumentInfo> {
  return new Promise((resolve, reject) => {
    const form = new FormData();
    form.append('file', file);
    form.append('tags', tags);
    const xhr = new XMLHttpRequest();
    xhr.open('POST', '/api/documents');
    for (const [name, value] of Object.entries(HEADERS)) xhr.setRequestHeader(name, value);
    xhr.upload.onprogress = (e) => e.lengthComputable && onProgress(Math.round((e.loaded / e.total) * 100));
    xhr.onload = () => (xhr.status === 202 ? resolve(JSON.parse(xhr.responseText) as DocumentInfo) : reject(toError(xhr.status, xhr.responseText)));
    xhr.onerror = () => reject(new ApiError(0, "Couldn't reach the server."));
    xhr.send(form);
  });
}

export interface AskHandlers {
  onWarning(warning: ScopeWarning): void;
  onCitations(citations: Citation[]): void;
  onDelta(text: string): void;
  onDone(done: DoneEvent): void;
}

export async function ask(
  question: string, documentIds: string[], history: HistoryTurn[], handlers: AskHandlers, signal: AbortSignal,
): Promise<void> {
  const response = await fetch('/api/chat', {
    method: 'POST',
    headers: { ...HEADERS, 'Content-Type': 'application/json' },
    body: JSON.stringify({ question, documentIds, history }),
    signal,
  });
  if (!response.ok || !response.body) throw toError(response.status, await response.text());

  let finished = false;
  for await (const { event, data } of readSse(response.body)) {
    const value: unknown = JSON.parse(data);
    if (event === 'warning') handlers.onWarning(value as ScopeWarning);
    else if (event === 'citations') handlers.onCitations(value as Citation[]);
    else if (event === 'delta') handlers.onDelta((value as { text: string }).text);
    else if (event === 'done') { finished = true; handlers.onDone(value as DoneEvent); }
    else if (event === 'error') throw new ApiError(500, (value as { message: string }).message);
  }
  if (!finished) throw new ApiError(0, 'The connection closed before the answer was complete. Try again.');
}
