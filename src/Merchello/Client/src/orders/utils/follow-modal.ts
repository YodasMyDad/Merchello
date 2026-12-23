export interface FollowedModal<TValue, TResponse> {
  /** What the dialog submitted. Missing when it was cancelled or closed with Escape. */
  value?: TValue;
  /** The answer to the last request the dialog made, also when it was closed first. Missing when it made none. */
  response?: TResponse;
  /** Whether the dialog was gone before the answer, so staff have not seen it. */
  isAnswerUnseen: boolean;
}

/**
 * Opens a dialog that saves by itself and waits for its last request. Escape closes such a dialog at any moment, while
 * the server goes on, so the page has to follow the request itself.
 */
export async function followModal<TValue, TResponse>(
  open: (onRequest: (request: Promise<TResponse>) => void) => Promise<TValue> | undefined,
): Promise<FollowedModal<TValue, TResponse>> {
  let request: Promise<TResponse> | undefined;
  let isAnswered = true;
  const value = await open((next) => {
    request = next;
    isAnswered = false;
    const done = (): void => {
      if (request === next) isAnswered = true;
    };
    void next.then(done, done);
  })?.catch(() => undefined);
  const isAnswerUnseen = !isAnswered;
  return { value, response: await request, isAnswerUnseen };
}
