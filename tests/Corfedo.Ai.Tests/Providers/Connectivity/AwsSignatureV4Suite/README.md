# AWS Signature Version 4 test suite

Header-signing cases from the AWS SigV4 test suite in
[awslabs/aws-c-auth](https://github.com/awslabs/aws-c-auth/tree/main/tests/aws-signing-test-suite/v4), licensed under the Apache License 2.0.
The cases cover normalized paths; cases for unnormalized paths (Amazon S3) and session tokens are not included, because provider credentials
have neither.
