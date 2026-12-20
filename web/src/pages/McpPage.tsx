import { useMemo, useState } from 'react'

const tools = [
  ['database.list_targets', 'Lists the registered database targets; connection strings are never returned.'],
  ['database.list_catalog', 'Lists user tables, views, procedures, and functions for one target.'],
  ['database.list_relationships', 'Lists explicit foreign-key relationships.'],
  ['database.describe_object', 'Shows an object definition, columns, and routine parameters.'],
  ['database.query_readonly', 'Runs a guarded SELECT. SQL Server also accepts a WITH query.'],
]

export default function McpPage() {
  const [copied, setCopied] = useState(false)
  const endpoint = useMemo(() => new URL('/mcp', window.location.origin).toString(), [])

  async function copyEndpoint() {
    try {
      await navigator.clipboard.writeText(endpoint)
      setCopied(true)
      window.setTimeout(() => setCopied(false), 1800)
    } catch {
      setCopied(false)
    }
  }

  return (
    <div className="card mcp-page">
      <h2>MCP integration</h2>
      <p className="hint">Connect an MCP-capable internal client to browse registered database schemas and request read-only data. This app hosts the service; it does not require an LLM.</p>

      <section className="mcp-section">
        <h3>Server endpoint</h3>
        <div className="mcp-endpoint">
          <code>{endpoint}</code>
          <button className="btn nav-button" type="button" onClick={copyEndpoint}>{copied ? 'Copied' : 'Copy URL'}</button>
        </div>
        <p className="hint">Use this URL as a streamable HTTP / JSON-RPC MCP server in your client configuration. The client must authenticate to SQL Deploy and have access to the selected workspace.</p>
      </section>

      <section className="mcp-section">
        <h3>Available tools</h3>
        <div className="mcp-tool-list">
          {tools.map(([name, description]) => <div className="mcp-tool" key={name}>
            <code>{name}</code>
            <span>{description}</span>
          </div>)}
        </div>
      </section>

      <section className="mcp-section">
        <h3>How clients should use it</h3>
        <ol className="mcp-steps">
          <li>Connect to the endpoint and call <code>initialize</code>.</li>
          <li>Call <code>database.list_targets</code> and select a target ID.</li>
          <li>Inspect the catalog or relationships before requesting an object definition or data.</li>
          <li>Use <code>database.query_readonly</code> for a single read-only <code>SELECT</code>. For PostgreSQL and MySQL, use simple queries without comments, custom functions or locking clauses.</li>
        </ol>
        <p className="hint">For a database dump, restore it into an isolated database on the original engine and register that database under Available Connections first.</p>
      </section>
    </div>
  )
}
