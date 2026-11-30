/** Receives product events; events go nowhere until a build registers a sink. */
export type AnalyticsSink = (event: string, properties?: Record<string, unknown>) => void;

let sink: AnalyticsSink = () => {};

/** Records a product event with the registered sink. */
export function capture(event: string, properties?: Record<string, unknown>) {
  sink(event, properties);
}

export function registerAnalytics(next: AnalyticsSink) {
  sink = next;
}
