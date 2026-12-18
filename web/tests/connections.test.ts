import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { buildConnectionString, DEFAULT_CONNECTION_FIELDS, type ConnectionFields } from '../src/connections'

// The API tests independently read these exact strings with SqlClient's parser.
const fixtures=JSON.parse(readFileSync(new URL('../../tests/fixtures/connection-strings.json',import.meta.url),'utf8')) as Array<{name:string,fields:ConnectionFields,connectionString:string}>
for(const fixture of fixtures) test(fixture.name,()=>assert.equal(buildConnectionString(fixture.fields),fixture.connectionString))

test('incomplete details and invalid timeouts are rejected without quoting input in errors',()=>{
  const fields={...DEFAULT_CONNECTION_FIELDS,server:'server',database:'App',username:'user',password:'private-value'}
  for(const change of [{server:''},{database:''},{username:''},{password:'secret\0value'},
    {connectTimeout:0},{connectTimeout:121},{connectTimeout:1.5},{connectTimeout:Number.NaN}]) {
    assert.throws(()=>buildConnectionString({...fields,...change}),error=>error instanceof Error && !error.message.includes('private-value') && !error.message.includes('secret'))
  }
})

test('Windows authentication excludes SQL credentials and only emits known options',()=>{
  const value=buildConnectionString({...DEFAULT_CONNECTION_FIELDS,server:'server',database:'App',authentication:'windows',username:'discarded-user',password:'discarded-secret'})
  assert.ok(value.includes('Integrated Security=True;'))
  assert.ok(!value.includes('discarded') && !value.includes('Password=') && !value.includes('User ID='))
  assert.ok(value.includes('Encrypt=True;TrustServerCertificate=False;'))
})

test('server setup can use the SQL login default database',()=>{
  const value=buildConnectionString({...DEFAULT_CONNECTION_FIELDS,server:'sql.example',username:'reader'},true)
  assert.equal(value,'Server="sql.example";User ID="reader";Password="";Encrypt=True;TrustServerCertificate=False;Connect Timeout=15;')
})

test('Entra service principal setup requires credentials and validates the server certificate',()=>{
  const fields:ConnectionFields={...DEFAULT_CONNECTION_FIELDS,server:'example.database.windows.net',database:'Inventory',
    authentication:'entra-service-principal',username:'application-id',password:'fake-client-secret',encrypt:false,trustServerCertificate:true}
  const value=buildConnectionString(fields,true)
  assert.ok(value.includes('Authentication=Active Directory Service Principal;'))
  assert.ok(value.includes('Encrypt=True;TrustServerCertificate=False;'))
  assert.throws(()=>buildConnectionString({...fields,password:''},true),/client secret/)
})

test('PostgreSQL and MySQL use native keys, quote credentials and verify TLS by default',()=>{
  const fields={...DEFAULT_CONNECTION_FIELDS,server:'db.example',username:'reader',password:'secret;"quote'}
  assert.equal(buildConnectionString({...fields,engine:'postgresql'},true),
    'Host="db.example";Port=5432;Username="reader";Password="secret;""quote";SSL Mode=VerifyFull;Timeout=15;')
  assert.equal(buildConnectionString({...fields,engine:'mysql',database:'Inventory',port:3307}),
    'Server="db.example";Port=3307;Database="Inventory";User ID="reader";Password="secret;""quote";SSL Mode=VerifyFull;Connection Timeout=15;')
  for(const port of [0,65536,1.1]) assert.throws(()=>buildConnectionString({...fields,engine:'mysql',port},true),/Port/)
  assert.throws(()=>buildConnectionString({...fields,engine:'postgresql',password:''},true),/password/)
})
