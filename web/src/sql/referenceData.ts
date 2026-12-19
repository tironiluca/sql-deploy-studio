import type { DatabaseEngine } from '../connections'

// The Query workspace executes plain SQL, so omit migration directives and rollback.
export function referenceQueryScript(content:string, engine:DatabaseEngine='sqlserver'):string {
  const up=/^\s*--\s*\+migrate\s+Up\s*$/gim,down=/^\s*--\s*\+migrate\s+Down\s*$/gim
  const ups=[...content.matchAll(up)],downs=[...content.matchAll(down)]
  if(ups.length!==1 || downs.length!==1 || downs[0].index! <= ups[0].index!)throw new Error('Keep exactly one Up section followed by one Down section before opening in Query.')
  const sql=content.slice(ups[0].index!+ups[0][0].length,downs[0].index).trim()
  if(!sql)throw new Error('The forward script is empty.')
  if(engine==='postgresql')return `BEGIN;\n${sql}\nCOMMIT;\n`
  if(engine==='mysql')return `SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;\nSTART TRANSACTION;\n${sql}\nCOMMIT;\n`
  return `SET XACT_ABORT ON;\nBEGIN TRY\nBEGIN TRANSACTION;\n${sql}\nCOMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\nIF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\nTHROW;\nEND CATCH;\n`
}
