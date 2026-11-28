#!/bin/sh
# Read-only inventory of the existing PhraseX stack. Never print environment
# variables, task secrets, database contents or Instagram credentials.
set -eu
export AWS_REGION=${AWS_REGION:-eu-west-2}
aws sts get-caller-identity --query Account --output text
aws ecs describe-services --cluster phrasex-prod --services api \
  --query 'services[].{service:serviceName,running:runningCount,desired:desiredCount,revision:taskDefinition}'
aws elbv2 describe-load-balancers --names phrasex-prod-api \
  --query 'LoadBalancers[].{dns:DNSName,state:State.Code,arn:LoadBalancerArn}'
aws rds describe-db-instances --db-instance-identifier phrasex-prod-postgres \
  --query 'DBInstances[].{engine:EngineVersion,encrypted:StorageEncrypted,backupDays:BackupRetentionPeriod,status:DBInstanceStatus}'
aws lambda get-function-configuration --function-name phrasex-prod-checker \
  --query '{code:CodeSha256,revision:RevisionId,vpc:VpcConfig.VpcId,lastModified:LastModified}'
aws cloudfront get-distribution --id E395XISZVP2YK1 \
  --query 'Distribution.{status:Status,domain:DomainName,aliases:DistributionConfig.Aliases.Items,certificate:DistributionConfig.ViewerCertificate.ACMCertificateArn}'
for host in phrasex.com www.phrasex.com api.phrasex.com; do
  dig +noall +answer "$host" A
  dig +noall +answer "$host" AAAA
done
failed=0
for url in https://phrasex.com https://www.phrasex.com https://api.phrasex.com/health; do
  curl --fail --silent --show-error --location --max-redirs 5 --max-time 20 \
    --proto '=https' --proto-redir '=https' -o /dev/null \
    -w '%{url_effective} HTTP %{http_code} TLS verification %{ssl_verify_result}\n' "$url" || failed=1
done
exit "$failed"
