export type JsonValue = null | boolean | number | string | JsonValue[] | { [key:string]:JsonValue }

export type JsonTreeNode = {
  path:string
  name:string
  label:string
  value:JsonValue
  children?:JsonTreeNode[]
}

export function createJsonTree(value:JsonValue):JsonTreeNode {
  const root:JsonTreeNode = { path:'$', name:'', label:'', value }
  const pending = [root]
  while (pending.length) {
    const node = pending.pop()!
    if (node.value === null || typeof node.value !== 'object') continue
    const array = Array.isArray(node.value)
    node.children = Object.entries(node.value).map(([key, child]) => ({
      path:array ? `${node.path}[${key}]` : /^[A-Za-z_$][\w$]*$/.test(key) ? `${node.path}.${key}` : `${node.path}[${JSON.stringify(key)}]`,
      name:key, label:array ? key : JSON.stringify(key), value:child,
    }))
    for (const child of node.children) pending.push(child)
  }
  return root
}

// Keep matching nodes and their ancestors so a search always retains its context.
export function searchJsonTree(root:JsonTreeNode, query:string) {
  const matches = new Set<string>(), visible = new Set<string>()
  const needle = query.trim().toLocaleLowerCase()
  if (!needle) return { matches, visible }
  const pending = [root], nodes:JsonTreeNode[] = []
  while (pending.length) {
    const node = pending.pop()!
    nodes.push(node)
    for (const child of node.children ?? []) pending.push(child)
  }
  for (let i = nodes.length - 1; i >= 0; i--) {
    const node = nodes[i]
    const value = node.children ? '' : typeof node.value === 'string' ? node.value : JSON.stringify(node.value)
    if (node.name.toLocaleLowerCase().includes(needle) || value.toLocaleLowerCase().includes(needle)) matches.add(node.path)
    if (matches.has(node.path) || node.children?.some(child => visible.has(child.path))) visible.add(node.path)
  }
  return { matches, visible }
}
