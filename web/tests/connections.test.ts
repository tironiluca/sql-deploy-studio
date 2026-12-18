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
