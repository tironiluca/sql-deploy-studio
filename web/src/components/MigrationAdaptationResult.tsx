import type { MigrationAdaptation } from '../api'

export default function MigrationAdaptationResult({ result }: { result:MigrationAdaptation }) {
  return <div className="migration-adaptation" role={result.deployable ? 'status' : 'alert'}>
    <p className={result.deployable ? 'success-message' : 'error-message'}>
      {!result.deployable ? 'The script still cannot be deployed. Review the notes below.'
        : result.changed ? `Adapted for ${result.mode} transaction mode. Review the script, then save it.`
        : 'No changes needed: the script already meets the deployment rules.'}
    </p>
    {result.changes.length > 0 && <ul>{result.changes.map((change,i) => <li key={i}>{change}</li>)}</ul>}
    {result.warnings.length > 0 && <ul className="hint">{result.warnings.map((warning,i) => <li key={i}>{warning}</li>)}</ul>}
  </div>
}
