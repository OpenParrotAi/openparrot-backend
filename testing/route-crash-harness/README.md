# Route process crash fixture

The PostgreSQL tests launch this child process, wait for a durable claim, and terminate it with `Process.Kill`. They cover a claim before execution, a simulated tool that has already written a durable effect, and a completed outcome before acknowledgement. Recovery must retain the request until reconciliation, clear chat activity, preserve completed outcomes, and never repeat the effect. The fixture uses an isolated test database supplied through an environment variable.
