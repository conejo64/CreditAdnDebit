# Stop dispatch after authorization cancellation

An authorization must not start the connector after its request has already been cancelled while publishing the outbound event. This narrow safeguard does not resolve Kafka event durability, retry safety, existing pending transactions, or cancellations after dispatch begins. Those remain covered by debit-pilot reliability work.
