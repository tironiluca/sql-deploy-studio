import type * as api from '../api'
import type { QueryComparisonOptions } from '../components/QueryComparisonResults'

export type QueryDocument = {
  panelVisible:boolean, editorShare:number, comparisonExpanded:boolean,
  position:{ line:number, column:number, selected:boolean, range?:[number,number] },
  id:string, name:string, sql:string, savedSql:string, selected:string[], suggestionTarget:string,
  results:api.QueryTargetResult[], activeTarget:string, output:'results'|'messages'|'compare', error:string,
  editorError:string, loading:boolean, cancelled:boolean, elapsed?:number,
  compareMode:boolean, comparison:QueryComparisonOptions,
  parameters:api.QueryParameter[], parameterValues:Record<string,string|null>,
  savedParameters:string,
  batchEvents:api.QueryBatchEvent[],
  runInfo?:{ count:number, sql:string, started:string, compare:boolean, lineOffset:number },
}
