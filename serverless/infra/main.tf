terraform {
  backend "s3" {}
  required_version = ">= 1.6.0"
  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 5.0"
    }
  }
}

provider "aws" {
  region = var.aws_region
}

locals {
  name = "phrasex-${var.environment}-serverless"
  tags = {
    Application = "PhraseX"
    Environment = var.environment
    ManagedBy   = "Terraform"
  }
}

# A distinct staging table avoids modifying the production database or state.
resource "aws_dynamodb_table" "app" {
  name             = local.name
  billing_mode     = "PAY_PER_REQUEST"
  stream_enabled   = true
  stream_view_type = "NEW_IMAGE"
  hash_key         = "pk"
  range_key        = "sk"

  attribute {
    name = "pk"
    type = "S"
  }
  attribute {
    name = "sk"
    type = "S"
  }

  point_in_time_recovery {
    enabled = true
  }
  ttl {
    attribute_name = "expiresAt"
    enabled        = true
  }
  attribute {
    name = "indexPk"
    type = "S"
  }
  attribute {
    name = "indexSk"
    type = "S"
  }
  global_secondary_index {
    name            = "directory"
    hash_key        = "indexPk"
    range_key       = "indexSk"
    projection_type = "KEYS_ONLY"
  }
  server_side_encryption {
    enabled = true
  }
  tags = local.tags
}

# Publisher implementation will consume this queue only after staging validation.
resource "aws_sqs_queue" "publisher_failures" {
  name                      = "${local.name}-publisher-failures"
  message_retention_seconds = 1209600
  sqs_managed_sse_enabled   = true
  tags                      = local.tags
}

resource "aws_scheduler_schedule_group" "posts" {
  name = local.name
  tags = local.tags
}

output "table_name" {
  value = aws_dynamodb_table.app.name
}
output "publisher_failure_queue_arn" {
  value = aws_sqs_queue.publisher_failures.arn
}
output "schedule_group_name" {
  value = aws_scheduler_schedule_group.posts.name
}
