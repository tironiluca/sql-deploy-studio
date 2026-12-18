export function looksLikeJson(value:unknown):value is string {
  if (typeof value !== 'string') return false
  const text = value.trim()
  if (!text || (text[0] !== '{' && text[0] !== '[')) return false
  try { JSON.parse(text); return true } catch { return false }
}
export function formatJson(text:string, indent = 2):string {
  return JSON.stringify(JSON.parse(text), null, indent)
}
export function minifyJson(text:string):string {
  return JSON.stringify(JSON.parse(text))
}
