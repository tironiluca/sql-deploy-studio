const genericFailure = 'Something went wrong. Please try again.'

// The message of a thrown value for display, or the fallback when it is not an Error.
export const errorMessage = (error: unknown, fallback = genericFailure) => error instanceof Error ? error.message : fallback

// Like errorMessage, but only the first line, for errors that carry a stack-like or multi-line detail.
export const errorLine = (error: unknown, fallback = genericFailure) => error instanceof Error ? error.message.split('\n')[0] : fallback
