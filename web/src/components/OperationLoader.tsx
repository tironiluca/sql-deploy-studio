type OperationLoaderProps = {
  message: string
  compact?: boolean
}

/** Consistent, accessible progress feedback for operations that may take time. */
export default function OperationLoader({ message, compact = false }: OperationLoaderProps) {
  return <div className={`operation-loader${compact ? ' operation-loader-compact' : ''}`} role="status" aria-live="polite">
    <span className="operation-loader-spinner" aria-hidden="true" />
    <span>{message}</span>
  </div>
}
