import { test } from 'node:test'
import assert from 'node:assert/strict'
import { normalizeComparisonPresets } from '../src/sql/comparisonPresets'

const options={ignoreCase:false,ignoreWhitespace:false,ignoreComments:false,ignoreIdentifierDelimiters:true,ignoreDefaultSchemaQualifiers:false,ignoreColumnCollation:false,ignoreIdentitySeed:false,ignoreIncrement:false,ignoreWithNocheckOnCheckConstraints:false,ignoreWithNocheckOnForeignKeys:false,defaultSchema:'dbo'}
test('comparison presets discard unknown scope and payload fields and reject duplicate or invalid entries',()=>{
  const preset={id:'one',name:' Tables ',objectTypes:['Unknown','View','Table','Table'],options:{...options,secret:'must not persist'},targetId:'private'}
  const normalized=normalizeComparisonPresets([preset,{...preset,id:'two'}, {...preset,id:'three',name:'Third',options:{...options,ignoreCase:'true'}}])
  assert.deepEqual(normalized,[{id:'one',name:'Tables',objectTypes:['Table','View'],options:{...options,ignoreCheckConstraintValueOrder:false,matchSourceColumnOrder:false,blockOnPossibleDataLoss:false}}])
  assert.deepEqual(normalizeComparisonPresets(null),[])
  assert.equal(normalizeComparisonPresets(Array.from({length:30},(_,i)=>({...preset,id:String(i),name:String(i)}))).length,25)
})

test('comparison presets retain the CHECK value-order option',()=>{
  const [preset]=normalizeComparisonPresets([{id:'checks',name:'Checks',objectTypes:['Table'],options:{...options,ignoreCheckConstraintValueOrder:true}}])
  assert.equal(preset.options.ignoreCheckConstraintValueOrder,true)
})

test('comparison presets retain the column order and data loss options and read them as off in older presets',()=>{
  const [preset]=normalizeComparisonPresets([{id:'script',name:'Script',objectTypes:['Table'],options:{...options,matchSourceColumnOrder:true,blockOnPossibleDataLoss:true}}])
  assert.equal(preset.options.matchSourceColumnOrder,true)
  assert.equal(preset.options.blockOnPossibleDataLoss,true)
  const [older]=normalizeComparisonPresets([{id:'older',name:'Older',objectTypes:['Table'],options}])
  assert.equal(older.options.matchSourceColumnOrder,false)
  assert.equal(older.options.blockOnPossibleDataLoss,false)
  // A value that is not a boolean is still rejected, optional or not.
  assert.deepEqual(normalizeComparisonPresets([{id:'bad',name:'Bad',objectTypes:['Table'],options:{...options,matchSourceColumnOrder:'yes'}}]),[])
})
