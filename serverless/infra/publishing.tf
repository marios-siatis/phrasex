variable "media_url" {
  type    = string
  default = "https://www.phrasex.com/"
}
variable "publish_enabled" {
  type    = bool
  default = false
}
resource "aws_kms_key" "accounts" {
  description         = "PhraseX staging Instagram credentials"
  enable_key_rotation = true
  tags                = local.tags
}
data "archive_file" "worker" {
  excludes    = ["test_worker.py", "__pycache__"]
  type        = "zip"
  source_dir  = "${path.module}/../scheduler"
  output_path = "${path.module}/.terraform/schedule-worker.zip"
}
locals {
  functions = toset(["dispatcher", "publisher"])
}
resource "aws_iam_role" "worker" {
  for_each           = local.functions
  name               = "${local.name}-${each.key}"
  assume_role_policy = jsonencode({ Version = "2012-10-17", Statement = [{ Effect = "Allow", Principal = { Service = "lambda.amazonaws.com" }, Action = "sts:AssumeRole" }] })
}
resource "aws_cloudwatch_log_group" "worker" {
  for_each          = local.functions
  name              = "/aws/lambda/${local.name}-${each.key}"
  retention_in_days = 14
  tags              = local.tags
}
resource "aws_iam_role_policy" "logs" {
  for_each = local.functions
  role     = aws_iam_role.worker[each.key].id
  policy   = jsonencode({ Version = "2012-10-17", Statement = [{ Effect = "Allow", Action = ["logs:CreateLogStream", "logs:PutLogEvents"], Resource = "${aws_cloudwatch_log_group.worker[each.key].arn}:*" }] })
}
resource "aws_iam_role" "target" {
  name               = "${local.name}-schedule-target"
  assume_role_policy = jsonencode({ Version = "2012-10-17", Statement = [{ Effect = "Allow", Principal = { Service = "scheduler.amazonaws.com" }, Action = "sts:AssumeRole", Condition = { ArnEquals = { "aws:SourceArn" = aws_scheduler_schedule_group.posts.arn } } }] })
}
resource "aws_lambda_function" "publisher" {
  function_name    = "${local.name}-publisher"
  role             = aws_iam_role.worker["publisher"].arn
  filename         = data.archive_file.worker.output_path
  source_code_hash = data.archive_file.worker.output_base64sha256
  handler          = "publish.handler"
  runtime          = "python3.12"
  timeout          = 90
  environment {
    variables = { TABLE = aws_dynamodb_table.app.name, KEY_ARN = aws_kms_key.accounts.arn, MEDIA_URL = var.media_url, GRAPH_VERSION = "v24.0", PUBLISH_ENABLED = tostring(var.publish_enabled) }
  }
  tags = local.tags
}
resource "aws_iam_role_policy" "publisher" {
  role = aws_iam_role.worker["publisher"].id
  policy = jsonencode({ Version = "2012-10-17", Statement = [
    { Effect = "Allow", Action = ["dynamodb:GetItem", "dynamodb:UpdateItem"], Resource = aws_dynamodb_table.app.arn },
    { Effect = "Allow", Action = "kms:Decrypt", Resource = aws_kms_key.accounts.arn, Condition = { StringEquals = { "kms:EncryptionContext:Application" = "PhraseX", "kms:EncryptionContext:Purpose" = "InstagramCredential" } } },
    { Effect = "Allow", Action = "sqs:SendMessage", Resource = aws_sqs_queue.publisher_failures.arn }
  ] })
}
resource "aws_lambda_function_event_invoke_config" "publisher" {
  function_name          = aws_lambda_function.publisher.function_name
  maximum_retry_attempts = 2
  destination_config {
    on_failure { destination = aws_sqs_queue.publisher_failures.arn }
  }
  depends_on = [aws_iam_role_policy.publisher]
}
resource "aws_iam_role_policy" "target" {
  role = aws_iam_role.target.id
  policy = jsonencode({ Version = "2012-10-17", Statement = [
    { Effect = "Allow", Action = "lambda:InvokeFunction", Resource = aws_lambda_function.publisher.arn },
    { Effect = "Allow", Action = "sqs:SendMessage", Resource = aws_sqs_queue.publisher_failures.arn }
  ] })
}
resource "aws_lambda_function" "dispatcher" {
  function_name    = "${local.name}-dispatcher"
  role             = aws_iam_role.worker["dispatcher"].arn
  filename         = data.archive_file.worker.output_path
  source_code_hash = data.archive_file.worker.output_base64sha256
  handler          = "worker.handler"
  runtime          = "python3.12"
  timeout          = 60
  environment {
    variables = { TABLE = aws_dynamodb_table.app.name, GROUP = aws_scheduler_schedule_group.posts.name, TARGET_ROLE = aws_iam_role.target.arn, PUBLISHER_ARN = aws_lambda_function.publisher.arn, DLQ_ARN = aws_sqs_queue.publisher_failures.arn }
  }
  tags = local.tags
}
resource "aws_iam_role_policy" "dispatcher" {
  role = aws_iam_role.worker["dispatcher"].id
  policy = jsonencode({ Version = "2012-10-17", Statement = [
    { Effect = "Allow", Action = ["scheduler:CreateSchedule", "scheduler:GetSchedule", "scheduler:DeleteSchedule"], Resource = "${replace(aws_scheduler_schedule_group.posts.arn, "schedule-group/", "schedule/")}/post-*" },
    { Effect = "Allow", Action = "iam:PassRole", Resource = aws_iam_role.target.arn, Condition = { StringEquals = { "iam:PassedToService" = "scheduler.amazonaws.com" } } },
    { Effect = "Allow", Action = "dynamodb:DeleteItem", Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringEquals" = { "dynamodb:LeadingKeys" = ["OUTBOX#SCHEDULE"] } } },
    { Effect = "Allow", Action = ["dynamodb:GetRecords", "dynamodb:GetShardIterator", "dynamodb:DescribeStream"], Resource = aws_dynamodb_table.app.stream_arn },
    { Effect = "Allow", Action = "dynamodb:ListStreams", Resource = "*" },
    { Effect = "Allow", Action = "sqs:SendMessage", Resource = aws_sqs_queue.publisher_failures.arn }
  ] })
}
resource "aws_lambda_event_source_mapping" "outbox" {
  event_source_arn       = aws_dynamodb_table.app.stream_arn
  function_name          = aws_lambda_function.dispatcher.arn
  starting_position      = "TRIM_HORIZON"
  batch_size             = 1
  maximum_retry_attempts = 5
  filter_criteria {
    filter {
      pattern = jsonencode({ eventName = ["INSERT"], dynamodb = { Keys = { pk = { S = ["OUTBOX#SCHEDULE"] } } } })
    }
  }
  destination_config {
    on_failure { destination_arn = aws_sqs_queue.publisher_failures.arn }
  }
  depends_on = [aws_iam_role_policy.dispatcher]
}
