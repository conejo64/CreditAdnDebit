# Delta: issuer-ledger-billing

## ADDED Requirements

### Requirement: Issuer authorization MUST decide and hold atomically
CardVault SHALL resolve the card token, apply the existing card, account, credit and risk rules, and store the decision, journal row and hold in one transaction. A declined authorization SHALL leave no hold.

#### Scenario: Approval places a hold
- GIVEN an active card with 100.00 available
- WHEN 25.50 is authorized
- THEN one hold and one journal row of 25.50 exist
- AND available credit is 74.50 and the posted balance does not change

#### Scenario: Two purchases compete for the same credit
- GIVEN 100.00 available
- WHEN two authorizations of 80.00 arrive at the same time
- THEN one is approved and the other is declined with code `51`

#### Scenario: Unknown token or different BIN
- WHEN the token does not exist or its card has another BIN
- THEN the request is declined with code `14`

#### Scenario: Blocked merchant or country
- WHEN the merchant category or country is blocked
- THEN the request is declined and no hold is placed

#### Scenario: Two purchases share the STAN
- WHEN two authorizations with different ids carry the same STAN
- THEN each one is decided by the rules and has its own hold

#### Scenario: Over-limit use
- WHEN an authorization is approved within the over-limit buffer
- THEN the over-limit use is recorded

#### Scenario: Failure while storing
- WHEN any write of the transaction fails
- THEN no decision, journal row or hold remains

### Requirement: Issuer operations MUST be idempotent by id
A repeated operation with the same id and content SHALL return the stored result without new effects. The same id with different content SHALL be a conflict.

#### Scenario: Concurrent duplicates
- WHEN the same authorization arrives twice at once
- THEN both receive the same result and one hold exists

#### Scenario: Declined authorization is retried
- GIVEN an authorization was declined and credit was later freed
- WHEN the same id is sent again
- THEN it is still declined

#### Scenario: Reused id
- WHEN an id is sent with another amount
- THEN the answer is a conflict and nothing changes

### Requirement: A void MUST win over a late authorization
A void SHALL release the authorization's hold, or prevent the authorization if it has not arrived.

#### Scenario: Void after approval
- WHEN an approved authorization without captures is voided
- THEN its hold is released

#### Scenario: Void arrives first
- GIVEN a void for an unknown id
- WHEN the authorization with that id arrives
- THEN it is declined and no hold is placed

#### Scenario: Both at once
- WHEN void and authorization arrive at the same time
- THEN no active hold remains

### Requirement: Captures and reversals MUST respect the hold
A capture SHALL post one `Clearing` entry of at most the pending amount of an active hold. It SHALL also produce the accounting entry, update the open statement and notify the customer. A reversal SHALL release only the pending amount. Every operation that changes a hold, including expiry, SHALL be serialized per account.

#### Scenario: Capture reaches accounting
- WHEN a capture is posted
- THEN its accounting entry exists and the open statement includes the amount

#### Scenario: Hold is past its expiry but not swept
- GIVEN a hold whose expiry has passed and is still marked active
- WHEN it is captured
- THEN the capture is declined

#### Scenario: Partial capture and reversal
- GIVEN a hold of 100.00
- WHEN 60.00 is captured and the authorization is then reversed
- THEN the posted balance is 60.00 and no amount is pending

#### Scenario: Capture above the pending amount
- WHEN 60.00 is captured twice, with different ids, on a hold of 100.00
- THEN the second is declined and the posted balance is 60.00

#### Scenario: Capture of a hold that is no longer active
- WHEN the hold is expired, released or voided
- THEN the capture is declined and nothing is posted

#### Scenario: Reversal after full capture
- WHEN the hold is fully captured
- THEN the reversal is declined and the balance does not change

#### Scenario: Reversal after expiry
- WHEN the hold has already expired
- THEN the reversal is accepted and releases nothing more

#### Scenario: Expiry races a capture
- WHEN a hold expires while it is being captured
- THEN either the capture is posted or the hold expires, never a lost capture
