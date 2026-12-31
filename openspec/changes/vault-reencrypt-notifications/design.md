# Design

- **One batch, one limit.** `take` covers both kinds of data: cards first, then notifications with what is left. `updatedCount` is the sum, so "repeat until 0" still works.
- **Every delivery status is migrated.** The retirement check stays a plain count, and no stored value depends on a retired key.
- **An unreadable destination does not block the rest.** Its key may already be gone from an earlier rotation. It is left unchanged, a corrupt one is logged without its content, and the batch continues with the next ones. The retirement check still counts it.
- **Cards still fail loudly.** An unreadable card stops the batch, as before.
- **The key id is always written with its ciphertext**, for cards and destinations. Otherwise a rollback during a batch, with another replica moving the same row, could store `k1` data labelled `k2`. Cards already had this problem.
- **The dispatcher is not affected.** The batch only writes the four encryption columns, and the dispatcher never writes them.
