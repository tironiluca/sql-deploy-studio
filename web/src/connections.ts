export const engineNames = { sqlserver:'SQL Server', postgresql:'PostgreSQL', mysql:'MySQL' } as const
export type DatabaseEngine = keyof typeof engineNames

export function selectedEngine(targets:{engine?:DatabaseEngine}[]):DatabaseEngine | 'mixed' {
  const engines = new Set(targets.map(target => target.engine ?? 'sqlserver'))
  return engines.size > 1 ? 'mixed' : targets[0]?.engine ?? 'sqlserver'
}

export interface ConnectionFields {
  engine?: DatabaseEngine
  port?: number
  server: string
  database: string
  authentication: 'sql' | 'windows' | 'entra-service-principal'
  username: string
  password: string
  encrypt: boolean
  trustServerCertificate: boolean
  connectTimeout: number
}

export const DEFAULT_CONNECTION_FIELDS: ConnectionFields = {
  server: '', database: '', authentication: 'sql', username: '', password: '',
  encrypt: true, trustServerCertificate: false, connectTimeout: 15,
}

export function connectionPalette(from:string, to:string, count:number):string[] {
  const channels = [1, 3, 5].map(index => [
    parseInt(from.slice(index, index + 2), 16),
    parseInt(to.slice(index, index + 2), 16),
  ])
  return Array.from({ length:count }, (_, index) => {
    const fraction = index / Math.max(1, count - 1)
    return '#' + channels.map(([start, end]) => Math.round(start + (end - start) * fraction).toString(16).padStart(2, '0')).join('')
  })
}

// ADO.NET connection-string values use doubled quotes inside a quoted value.
// Quote every text field so separators and option names remain literal values.
export function buildConnectionString(fields: ConnectionFields, allowDefaultDatabase = false): string {
  if (!fields.server.trim() || (!allowDefaultDatabase && !fields.database.trim()))
    throw new Error(allowDefaultDatabase ? 'Enter a server.' : 'Enter a server and database.')
  if (!Number.isInteger(fields.connectTimeout) || fields.connectTimeout < 1 || fields.connectTimeout > 120)
    throw new Error('Connection timeout must be a whole number from 1 to 120 seconds.')
  const entra = fields.authentication === 'entra-service-principal'
  if (fields.authentication !== 'sql' && fields.authentication !== 'windows' && !entra) throw new Error('Choose an authentication mode.')
  if (fields.authentication === 'sql' && !fields.username.trim()) throw new Error('Enter the SQL login name.')
  if (entra && (!fields.username.trim() || !fields.password)) throw new Error('Enter the Entra application client ID and client secret.')
  const quote = (value: string) => {
    if (value.includes('\0')) throw new Error('Connection details cannot contain null characters.')
    return '"' + value.replaceAll('"', '""') + '"'
  }
  if (fields.engine && fields.engine !== 'sqlserver') {
    const pg = fields.engine === 'postgresql'
    if (fields.authentication !== 'sql' || !fields.password) throw new Error('Enter a username and password.')
    const port = fields.port ?? (pg ? 5432 : 3306)
    if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error('Port must be a whole number from 1 to 65535.')
    const tls = !fields.encrypt ? (pg ? 'Disable' : 'Disabled') : fields.trustServerCertificate ? (pg ? 'Require' : 'Required') : 'VerifyFull'
    const options = [`${pg ? 'Host' : 'Server'}=${quote(fields.server.trim())}`, `Port=${port}`]
    if (fields.database.trim()) options.push(`Database=${quote(fields.database.trim())}`)
    options.push(`${pg ? 'Username' : 'User ID'}=${quote(fields.username)}`, `Password=${quote(fields.password)}`,
      `SSL Mode=${tls}`, `${pg ? 'Timeout' : 'Connection Timeout'}=${fields.connectTimeout}`)
    return options.join(';') + ';'
  }
  const options = [`Server=${quote(fields.server.trim())}`]
  if (fields.database.trim()) options.push(`Database=${quote(fields.database.trim())}`)
  if (fields.authentication === 'windows') options.push('Integrated Security=True')
  else {
    if (entra) options.push('Authentication=Active Directory Service Principal')
    options.push(`User ID=${quote(fields.username)}`, `Password=${quote(fields.password)}`)
  }
  options.push(`Encrypt=${entra || fields.encrypt ? 'True' : 'False'}`,
    `TrustServerCertificate=${!entra && fields.trustServerCertificate ? 'True' : 'False'}`, `Connect Timeout=${fields.connectTimeout}`)
  return options.join(';') + ';'
}
