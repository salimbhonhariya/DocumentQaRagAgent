import { expect, test } from 'vitest';
import { readSse, type SseEvent } from './sse';
import { checkFile, formatSize, splitCitations } from './upload';

async function parse(chunks: Uint8Array[]): Promise<SseEvent[]> {
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) controller.enqueue(chunk);
      controller.close();
    },
  });
  const events: SseEvent[] = [];
  for await (const e of readSse(stream)) events.push(e);
  return events;
}

const sample = 'event: delta\ndata: {"text":"Größe 25 €"}\n\nevent: done\ndata: {"a":1}\n\n';

test('reads events split at any byte, including inside a character', async () => {
  const bytes = new TextEncoder().encode(sample);
  const expected = [{ event: 'delta', data: '{"text":"Größe 25 €"}' }, { event: 'done', data: '{"a":1}' }];
  for (let i = 1; i < bytes.length; i++) expect(await parse([bytes.slice(0, i), bytes.slice(i)])).toEqual(expected);
});

test('handles Windows line endings split between reads', async () => {
  const bytes = new TextEncoder().encode(sample.replaceAll('\n', '\r\n'));
  expect(await parse([...bytes].map((b) => new Uint8Array([b])))).toHaveLength(2);
});

test('checks files before upload', () => {
  const config = { maxUploadBytes: 1024 * 1024, allowedExtensions: ['.pdf', '.md'], demoMode: true };
  expect(checkFile({ name: 'Report.PDF', size: 10 }, config)).toBeNull();
  expect(checkFile({ name: 'run.exe', size: 10 }, config)).toContain("isn't supported");
  expect(checkFile({ name: 'a.md', size: 0 }, config)).toContain('empty');
  expect(checkFile({ name: 'a.md', size: 2 * 1024 * 1024 }, config)).toContain('1 MB');
  expect(formatSize(20 * 1024 * 1024)).toBe('20 MB');
});

test('separates citations from text', () => {
  expect(splitCitations('25 days [1][2].')).toEqual(['25 days ', 1, 2, '.']);
});
