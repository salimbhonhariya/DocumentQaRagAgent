import type { AppConfig } from './types';

/** Quick check before sending. The server checks again, including the file's contents. */
export function checkFile(file: { name: string; size: number }, config: AppConfig): string | null {
  const dot = file.name.lastIndexOf('.');
  const extension = dot < 0 ? '' : file.name.slice(dot).toLowerCase();
  if (!config.allowedExtensions.includes(extension))
    return `This file type isn't supported. Use ${config.allowedExtensions.join(', ')}.`;
  if (file.size === 0) return 'The file is empty.';
  if (file.size > config.maxUploadBytes) return `The file is larger than ${formatSize(config.maxUploadBytes)}.`;
  return null;
}

export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1).replace('.0', '')} MB`;
}

/** Splits an answer into plain text and citation numbers: "25 days [1]" -> "25 days ", 1. */
export function splitCitations(text: string): (string | number)[] {
  return text.split(/(\[\d{1,3}\])/).filter((p) => p !== '').map((p) => {
    const match = /^\[(\d{1,3})\]$/.exec(p);
    return match ? Number(match[1]) : p;
  });
}
