namespace ShiftWise.Api.Events;

public class KafkaOptions
{
    // Empty means the event pipeline is switched off (the default for local dev).
    public string BootstrapServers { get; set; } = "";
    public string Topic { get; set; } = "shiftwise.shift-events";
    public string DeadLetterTopic { get; set; } = "shiftwise.shift-events.dlq";
    public string ConsumerGroup { get; set; } = "shiftwise-payroll";
    public int PublishBatchSize { get; set; } = 100;
    public int MaxApplyAttempts { get; set; } = 3;
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
}
