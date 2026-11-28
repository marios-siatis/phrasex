variable "api_config_secret_arn" {
  description = "Staging JSON secret with Jwt and Pexels configuration"
  type        = string
}
variable "api_package" {
  description = "Path to the published staging Lambda zip"
  type        = string
}
resource "aws_iam_role" "api" {
  name               = "${local.name}-api"
  assume_role_policy = aws_iam_role.worker["publisher"].assume_role_policy
}
resource "aws_cloudwatch_log_group" "api" {
  name              = "/aws/lambda/${local.name}-api"
  retention_in_days = 14
  tags              = local.tags
}
resource "aws_iam_role_policy" "api" {
  role = aws_iam_role.api.id
  policy = jsonencode({ Version = "2012-10-17", Statement = [
    { Effect = "Allow", Action = ["dynamodb:GetItem", "dynamodb:PutItem", "dynamodb:UpdateItem", "dynamodb:Query"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["USER#*", "EMAIL#*", "CATEGORIES"] } } },
    { Effect = "Allow", Action = ["dynamodb:Query", "dynamodb:PutItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringEquals" = { "dynamodb:LeadingKeys" = ["SITEBRANDINGS"] } } },
    { Effect = "Allow", Action = ["dynamodb:Query", "dynamodb:GetItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["CATALOG#*", "QUOTE#*", "TAGS"] } } },
    { Effect = "Allow", Action = "dynamodb:ConditionCheckItem", Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["QUOTE#*", "USER#*"] } } },
    { Effect = "Allow", Action = "dynamodb:DeleteItem", Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["USER#*"] } } },
    { Effect = "Allow", Action = "dynamodb:Query", Resource = "${aws_dynamodb_table.app.arn}/index/directory", Condition = { "ForAllValues:StringEquals" = { "dynamodb:LeadingKeys" = ["USER_DIRECTORY"] } } },
    { Effect = "Allow", Action = "dynamodb:DeleteItem", Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["EMAIL#*"] } } },
    { Effect = "Allow", Action = "dynamodb:Query", Resource = "${aws_dynamodb_table.app.arn}/index/directory", Condition = { "ForAllValues:StringEquals" = { "dynamodb:LeadingKeys" = ["INSTAGRAM_DIRECTORY"] } } },
    { Effect = "Allow", Action = ["dynamodb:PutItem", "dynamodb:GetItem", "dynamodb:ConditionCheckItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["INSTAGRAM#*", "INSTAGRAM_USER#*"] } } },
    { Effect = "Allow", Action = ["dynamodb:PutItem", "dynamodb:DeleteItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["OAUTH#*"] } } },
    { Effect = "Allow", Action = "kms:Encrypt", Resource = aws_kms_key.accounts.arn, Condition = { StringEquals = { "kms:EncryptionContext:Application" = "PhraseX", "kms:EncryptionContext:Purpose" = "InstagramCredential" } } },
    { Effect = "Allow", Action = "s3:PutObject", Resource = "${aws_s3_bucket.rendered.arn}/quotes/*" },
    { Effect = "Allow", Action = ["dynamodb:PutItem", "dynamodb:Query", "dynamodb:BatchWriteItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["TEXTQUOTES", "CATALOG#*", "TAG#*", "TAGS", "QUOTE#*"] } } },
    { Effect = "Allow", Action = "dynamodb:Query", Resource = "${aws_dynamodb_table.app.arn}/index/directory", Condition = { "ForAllValues:StringEquals" = { "dynamodb:LeadingKeys" = ["POST_DIRECTORY"] } } },
    { Effect = "Allow", Action = ["dynamodb:PutItem", "dynamodb:UpdateItem", "dynamodb:GetItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["POST#*", "ACTIVE#*", "OUTBOX#SCHEDULE"] } } },
    { Effect = "Allow", Action = ["dynamodb:DeleteItem", "dynamodb:UpdateItem", "dynamodb:Query"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["INSTAGRAM#*", "INSTAGRAM_USER#*", "QUOTE#*", "TAG#*", "CATALOG#*"] } } },
    { Effect = "Allow", Action = "dynamodb:Query", Resource = "${aws_dynamodb_table.app.arn}/index/directory", Condition = { "ForAllValues:StringLike" = { "dynamodb:LeadingKeys" = ["MEMBERSHIPS#*"] } } },
    { Effect = "Allow", Action = ["dynamodb:PutItem", "dynamodb:DeleteItem"], Resource = aws_dynamodb_table.app.arn, Condition = { "ForAllValues:StringEquals" = { "dynamodb:LeadingKeys" = ["OUTBOX#STUDIO"] } } },
    { Effect = "Allow", Action = "secretsmanager:GetSecretValue", Resource = var.api_config_secret_arn },
    { Effect = "Allow", Action = ["logs:CreateLogStream", "logs:PutLogEvents"], Resource = "${aws_cloudwatch_log_group.api.arn}:*" }
  ] })
}
resource "aws_lambda_function" "api" {
  function_name    = "${local.name}-api"
  role             = aws_iam_role.api.arn
  runtime          = "dotnet8"
  handler          = "PhraseX.Staging.Api"
  filename         = var.api_package
  source_code_hash = filebase64sha256(var.api_package)
  memory_size      = 512
  timeout          = 28
  environment {
    variables = { TABLE = aws_dynamodb_table.app.name, API_CONFIG_SECRET = var.api_config_secret_arn, KEY_ARN = aws_kms_key.accounts.arn, Storage__BucketName = aws_s3_bucket.rendered.bucket, Storage__PublicBaseUrl = "https://${aws_cloudfront_distribution.rendered.domain_name}" }
  }
  tags = local.tags
}
resource "aws_apigatewayv2_api" "app" {
  name          = local.name
  protocol_type = "HTTP"
  cors_configuration {
    allow_origins = ["http://localhost:5173", "https://phrasex.com", "https://www.phrasex.com"]
    allow_methods = ["GET", "POST", "PUT", "DELETE", "OPTIONS"]
    allow_headers = ["authorization", "content-type"]
  }
  tags = local.tags
}
resource "aws_apigatewayv2_integration" "api" {
  api_id                 = aws_apigatewayv2_api.app.id
  integration_type       = "AWS_PROXY"
  integration_uri        = aws_lambda_function.api.invoke_arn
  payload_format_version = "2.0"
}
resource "aws_apigatewayv2_route" "default" {
  api_id    = aws_apigatewayv2_api.app.id
  route_key = "$default"
  target    = "integrations/${aws_apigatewayv2_integration.api.id}"
}
resource "aws_apigatewayv2_stage" "staging" {
  api_id      = aws_apigatewayv2_api.app.id
  name        = "$default"
  auto_deploy = true
  default_route_settings {
    throttling_rate_limit  = 20
    throttling_burst_limit = 40
  }
}
resource "aws_lambda_permission" "api" {
  action        = "lambda:InvokeFunction"
  function_name = aws_lambda_function.api.function_name
  principal     = "apigateway.amazonaws.com"
  source_arn    = "${aws_apigatewayv2_api.app.execution_arn}/*"
}
output "staging_api" { value = aws_apigatewayv2_api.app.api_endpoint }
