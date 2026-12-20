import { test } from 'node:test'
import assert from 'node:assert/strict'
import { groupConnections, serverAliasOf, serverAliases } from '../src/components/ConnectionGroups'
import { headerStyle } from '../src/components/ConnectionContext'

test('server groups retain databases, distinct instances and ports, sorted entries, and unknown endpoints',()=>{
  const targets=[['z','HOST'],['a','host'],['instance','host\\one'],['port','host,1444'],['unknown',null]].map(([name,server])=>({id:name!,name:name!,tags:[],connectionStringMasked:'********',connectionContext:server ? {entryId:name!,server}:null}))
  const groups=new Map(groupConnections(targets,true))
  assert.deepEqual(groups.get('host')?.map(t=>t.name),['a','z'])
  assert.equal(groups.size,4)
  assert.equal(groups.get('Unknown server')?.length,1)
  assert.equal(groupConnections(targets,false).length,1)
})

test('a friendly server name groups connections, is shared by unnamed connections on that server, and may span servers',()=>{
  const entry=(name:string,server:string|null,serverAlias?:string)=>({id:name,name,tags:[],connectionStringMasked:'********',connectionContext:{entryId:name,server,serverAlias}})
  const targets=[entry('a','host\\one','Production'),entry('b','host\\one'),entry('c','dr-host','production'),entry('d','other'),entry('e','other','Reporting'),entry('f','plain'),entry('g',null,'Unplaced'),entry('h',null)]
  const groups=groupConnections(targets,true)
  assert.deepEqual(groups.map(([name,items])=>[name,items.map(t=>t.name)]),[
    ['plain',['f']],['Production',['a','b','c']],['Reporting',['d','e']],['Unknown server',['h']],['Unplaced',['g']],
  ])
  assert.equal(groupConnections(targets,false).length,1)
})

test('searching can match the friendly name a connection inherits from its server',()=>{
  const targets=[{id:'a',name:'a',tags:[],connectionStringMasked:'',connectionContext:{entryId:'a',server:'host',serverAlias:'Production'}},{id:'b',name:'b',tags:[],connectionStringMasked:'',connectionContext:{entryId:'b',server:'host'}}]
  const aliases=serverAliases(targets)
  assert.deepEqual(targets.map(t=>serverAliasOf(t,aliases)),['Production','Production'])
  assert.equal(serverAliasOf({...targets[1],connectionContext:{entryId:'c',server:'elsewhere'}},aliases),'')
})

test('header colors validate strictly and choose readable foregrounds',()=>{
  assert.equal(headerStyle('#FFFFFF')?.color,'#000000')
  assert.equal(headerStyle('#000000')?.color,'#FFFFFF')
  assert.equal(headerStyle('red;display:none'),undefined)
})


test('native endpoints keep distinct ports and same-database entries retain independent profile and color',()=>{
  const entry=(id:string,engine:'sqlserver'|'postgresql'|'mysql',server:string|null,headerColor:string)=>({
    id,name:id,engine,tags:[],connectionStringMasked:'********',
    connectionContext:{entryId:id,server,database:'One',profileName:id,headerColor}
  })
  const targets=[
    entry('pg-one','postgresql','host:5432','#FFFFFF'),
    entry('pg-two','postgresql','HOST:5432','#000000'),
    entry('pg-other','postgresql','host:5433','#123456'),
    entry('mysql','mysql','host:3306','#123456'),
    entry('sql','sqlserver','host,1433','#123456'),
    entry('no-metadata','mysql',null,'#123456')
  ]
  const groups=new Map(groupConnections(targets,true))
  const pg=groups.get('host:5432')!
  assert.equal(groups.size,5)
  assert.deepEqual(pg.map(t=>t.connectionContext.entryId),['pg-one','pg-two'])
  assert.deepEqual(pg.map(t=>t.connectionContext.profileName),['pg-one','pg-two'])
  assert.deepEqual(pg.map(t=>headerStyle(t.connectionContext.headerColor)?.color),['#000000','#FFFFFF'])
  assert.equal(groups.get('host:5433')?.length,1)
  assert.equal(groups.get('host:3306')?.length,1)
  assert.equal(groups.get('host,1433')?.length,1)
  assert.equal(groups.get('Unknown server')?.length,1)
})
