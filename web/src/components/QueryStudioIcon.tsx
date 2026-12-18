export default function StudioIcon({ name }:{ name:'database'|'objects'|'panel'|'expand'|'plus'|'close'|'code'|'split' }) {
  const paths = {
    database:'M18 5c0 1.7-3.1 3-7 3S4 6.7 4 5s3.1-3 7-3 7 1.3 7 3ZM4 5v12c0 1.7 3.1 3 7 3s7-1.3 7-3V5M4 11c0 1.7 3.1 3 7 3s7-1.3 7-3',
    objects:'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
    panel:'M3 4h18v16H3zM3 13h18', expand:'M8 3H3v5M16 3h5v5M21 16v5h-5M8 21H3v-5',
    split:'M3 4h18v16H3zM12 4v16',
    plus:'M12 5v14M5 12h14', close:'m6 6 12 12M18 6 6 18', code:'m8 6-6 6 6 6M16 6l6 6-6 6',
  }
  return <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={paths[name]} /></svg>
}
