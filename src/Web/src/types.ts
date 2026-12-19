export type DocumentStatus = 'Uploaded' | 'Processing' | 'Chunking' | 'Indexed' | 'Ready' | 'Failed';

export interface DocumentInfo {
  id: string;
  fileName: string;
  contentType: string;
  sizeBytes: number;
  tags: string[];
  status: DocumentStatus;
  error?: string | null;
  pageCount?: number | null;
  chunkCount?: number | null;
  extractor?: string | null;
  version: number;
  blobName: string;
  uploadedAt: string;
  updatedAt: string;
  readyAt?: string | null;
}

export interface AppConfig {
  maxUploadBytes: number;
  allowedExtensions: string[];
  user?: string | null;
  demoMode: boolean;
}

export interface Citation {
  number: number;
  documentId: string;
  fileName: string;
  blobName: string;
  page?: number | null;
  section?: string | null;
  chunkId: string;
  chunkIndex: number;
  excerpt: string;
  score: number;
}

export interface DoneEvent {
  answer: string;
  grounded: boolean;
  refused: boolean;
  cited: number[];
}

export interface ScopeWarning {
  message: string;
  skipped: { id: string; fileName: string; status: DocumentStatus }[];
}

export interface HistoryTurn {
  role: 'user' | 'assistant';
  content: string;
}

export const isInProgress = (d: DocumentInfo) => d.status !== 'Ready' && d.status !== 'Failed';
