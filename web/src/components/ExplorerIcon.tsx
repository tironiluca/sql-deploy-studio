export type IconName ='chevron' | 'server' | 'database' | 'folder' | 'table' | 'view' | 'function' | 'procedure' | 'type' | 'synonym' | 'refresh' | 'collapse' | 'objects'

export default function ExplorerIcon({ name, expanded = false }:{ name:IconName, expanded?:boolean }) {
  const paths:Record<IconName, string> = {
    chevron:'m6 3 5 5-5 5',
    server:'M3.5 1.5h8v13h-8zM5.5 4h4M5.5 6h4M5.5 11h1',
    database:'M13.5 3.5c0 1.1-2.5 2-5.5 2s-5.5-.9-5.5-2 2.5-2 5.5-2 5.5.9 5.5 2ZM2.5 3.5v9c0 1.1 2.5 2 5.5 2s5.5-.9 5.5-2v-9',
    folder:'M1.5 4.5v9h13v-10h-7l-1-2h-4v3Z',
    table:'M1.5 2.5h13v11h-13zM1.5 6h13M1.5 9.5h13M6 6v7.5M10 6v7.5',
    view:'M1.5 2.5h13v11h-13zM1.5 6h13M6 6v7.5M10 6v7.5M3 4h1',
    function:'M11 2H8L5 14H2M4 6h7m0 3 3 4m0-4-3 4',
    procedure:'M3 1.5h7l3 3v10H3zM10 1.5v3h3M5 8l2 2-2 2M9 12h2',
    type:'M2 3h12M8 3v10M5 13h6',
    synonym:'M6 10l4-4M6 6l2-2a3 3 0 0 1 4 4l-2 2M10 10l-2 2a3 3 0 0 1-4-4l2-2',
    refresh:'M13.5 6a5.5 5.5 0 1 0 0 4M13.5 1.5V6H9',
    collapse:'M5 5V1.5h9.5V11H11M1.5 5h9.5v9.5H1.5zM4 10h4.5',
    objects:'M2 2h5v5H2zM10 2h4v5h-4zM2 10h5v4H2zM10 10h4v4h-4z',
  }
  return <svg className={`explorer-icon explorer-icon-${name}${expanded ? ' is-expanded' : ''}`} viewBox="0 0 16 16" width="16" height="16" fill={name === 'folder' ? 'currentColor' : 'none'} stroke="currentColor" strokeWidth="1" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={paths[name]} /></svg>
}
