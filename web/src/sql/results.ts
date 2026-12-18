export type CellValue = unknown
export const cellText = (value:CellValue):string => value == null ? '' : typeof value === 'object' ? JSON.stringify(value) : String(value)
export function compareCells(a:CellValue, b:CellValue):number {
  if (a == null) return b == null ? 0 : -1
  if (b == null) return 1
  if (typeof a === 'number' && typeof b === 'number') return a - b
  if (typeof a === 'boolean' && typeof b === 'boolean') return Number(a) - Number(b)
  return cellText(a).localeCompare(cellText(b), undefined, { numeric:true, sensitivity:'base' })
}
export function delimitedText(rows:CellValue[][], separator:','|'\t'):string {
  return rows.map(row => row.map(value => {
    let text = cellText(value)
    // Prevent spreadsheet formulas in database text/header values. Actual
    // numeric values (including negative numbers) retain their numeric form.
    if (typeof value === 'string' && /^[\s]*[=+@-]|^[\t\r\n]/.test(text)) text = `'${text}`
    return separator === ',' || /["\t\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text
  }).join(separator)).join('\r\n')
}
export function downloadSql(filename:string, script:string) {
  const url = URL.createObjectURL(new Blob([script], { type:'text/plain;charset=utf-8' }))
  const link = document.createElement('a')
  link.href = url; link.download = filename.replace(/[<>:"/\\|?*\x00-\x1F]/g, '_')
  document.body.appendChild(link); link.click(); link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
export function downloadFile(filename:string, blob:Blob) {
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = url; link.download = filename.replace(/[<>:"/\\|?*\x00-\x1F]/g, '_')
  document.body.appendChild(link); link.click(); link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
export function downloadCsv(filename:string, columns:string[], rows:CellValue[][]) {
  const url = URL.createObjectURL(new Blob(['\uFEFF', delimitedText([columns, ...rows], ',')], { type:'text/csv;charset=utf-8;' }))
  const link = document.createElement('a')
  link.href = url; link.download = filename.replace(/[<>:"/\\|?*\x00-\x1F]/g, '_')
  document.body.appendChild(link); link.click(); link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
