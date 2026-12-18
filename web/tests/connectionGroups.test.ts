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
