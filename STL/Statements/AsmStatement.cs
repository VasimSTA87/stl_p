using System;
using STL.LIb;

namespace STL.Statements
{
    internal interface AsmLabeledStatement
    {
        string LabelName { get; }
    }

    internal sealed class AsmLabelStatement : Statement, AsmLabeledStatement
    {
        public string LabelName { get; private set; }

        public AsmLabelStatement(string labelName)
        {
            LabelName = labelName;
        }

        public void Execute()
        {
        }
    }

    internal sealed class AsmJumpException : Exception
    {
        public string LabelName { get; private set; }

        public AsmJumpException(string labelName)
        {
            LabelName = labelName;
        }
    }

    internal enum AsmJumpCondition
    {
        Always,
        Equal,
        NotEqual,
        Greater,
        Less,
        GreaterOrEqual,
        LessOrEqual
    }

    internal sealed class AsmJumpStatement : Statement
    {
        private readonly string labelName;
        private readonly AsmJumpCondition condition;

        public AsmJumpStatement(string labelName, AsmJumpCondition condition)
        {
            this.labelName = labelName;
            this.condition = condition;
        }

        public void Execute()
        {
            bool shouldJump = condition == AsmJumpCondition.Always
                || (condition == AsmJumpCondition.Equal && LowLevelRuntime.ZeroFlag)
                || (condition == AsmJumpCondition.NotEqual && !LowLevelRuntime.ZeroFlag)
                || (condition == AsmJumpCondition.Greater && LowLevelRuntime.GreaterFlag)
                || (condition == AsmJumpCondition.Less && LowLevelRuntime.LessFlag)
                || (condition == AsmJumpCondition.GreaterOrEqual && (LowLevelRuntime.GreaterFlag || LowLevelRuntime.ZeroFlag))
                || (condition == AsmJumpCondition.LessOrEqual && (LowLevelRuntime.LessFlag || LowLevelRuntime.ZeroFlag));

            if (shouldJump)
                throw new AsmJumpException(labelName);
        }
    }

    internal interface AsmOperand
    {
        int Read();
        bool CanWrite { get; }
        void Write(int value);
    }

    internal sealed class AsmImmediateOperand : AsmOperand
    {
        private readonly int value;

        public AsmImmediateOperand(int value)
        {
            this.value = value;
        }

        public int Read()
        {
            return value;
        }

        public bool CanWrite { get { return false; } }

        public void Write(int value)
        {
            throw new Exception("Cannot write to immediate operand.");
        }
    }

    internal sealed class AsmVariableOperand : AsmOperand
    {
        private readonly string name;

        public AsmVariableOperand(string name)
        {
            this.name = name;
        }

        public int Read()
        {
            return Variables.Get(name).ToInt();
        }

        public bool CanWrite { get { return true; } }

        public void Write(int value)
        {
            Variables.Set(name, new DoubleValue(value));
        }
    }

    internal interface AsmAddress
    {
        int Resolve();
    }

    internal sealed class AsmImmediateAddress : AsmAddress
    {
        private readonly int address;

        public AsmImmediateAddress(int address)
        {
            this.address = address;
        }

        public int Resolve()
        {
            return address;
        }
    }

    internal sealed class AsmVariableAddress : AsmAddress
    {
        private readonly string variable;

        public AsmVariableAddress(string variable)
        {
            this.variable = variable;
        }

        public int Resolve()
        {
            return Variables.Get(variable).ToInt();
        }
    }

    internal sealed class AsmMemoryOperand : AsmOperand
    {
        private readonly AsmAddress address;

        public AsmMemoryOperand(AsmAddress address)
        {
            this.address = address;
        }

        public int Read()
        {
            return LowLevelRuntime.Load(address.Resolve());
        }

        public bool CanWrite { get { return true; } }

        public void Write(int value)
        {
            LowLevelRuntime.Store(address.Resolve(), value);
        }
    }

    internal enum AsmInstructionKind
    {
        Mov,
        Add,
        Sub,
        And,
        Or,
        Xor,
        Shl,
        Shr,
        Not,
        Cmp
    }

    internal sealed class AsmInstructionStatement : Statement
    {
        private readonly AsmInstructionKind instruction;
        private readonly AsmOperand left;
        private readonly AsmOperand right;

        public AsmInstructionStatement(AsmInstructionKind instruction, AsmOperand left, AsmOperand right)
        {
            this.instruction = instruction;
            this.left = left;
            this.right = right;
        }

        public void Execute()
        {
            if (instruction == AsmInstructionKind.Not)
            {
                EnsureDestination();
                left.Write(~left.Read());
                return;
            }

            if (instruction == AsmInstructionKind.Cmp)
            {
                int leftValue = left.Read();
                int rightValue = right.Read();
                LowLevelRuntime.SetCompareFlags(leftValue, rightValue);
                return;
            }

            EnsureDestination();
            int l = left.Read();
            int r = right.Read();

            switch (instruction)
            {
                case AsmInstructionKind.Mov:
                    left.Write(r);
                    return;
                case AsmInstructionKind.Add:
                    left.Write(l + r);
                    return;
                case AsmInstructionKind.Sub:
                    left.Write(l - r);
                    return;
                case AsmInstructionKind.And:
                    left.Write(l & r);
                    return;
                case AsmInstructionKind.Or:
                    left.Write(l | r);
                    return;
                case AsmInstructionKind.Xor:
                    left.Write(l ^ r);
                    return;
                case AsmInstructionKind.Shl:
                    left.Write(l << r);
                    return;
                case AsmInstructionKind.Shr:
                    left.Write(l >> r);
                    return;
                default:
                    throw new Exception("Unknown asm instruction.");
            }
        }

        private void EnsureDestination()
        {
            if (left == null || !left.CanWrite)
                throw new Exception("Instruction destination is not writable.");
        }
    }
}
